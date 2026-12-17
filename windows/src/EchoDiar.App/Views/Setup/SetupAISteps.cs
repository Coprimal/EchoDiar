using System.ComponentModel;
using System.Globalization;
using EchoDiar.AI;
using EchoDiar.AI.Cloud;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Models;
using EchoDiar.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static EchoDiar.App.Views.ProviderModelFields;

namespace EchoDiar.App.Views;

/// <summary>
/// The base of the AI steps of the "Set up EchoDiar" window (macOS SetupAISteps.swift), built in code as
/// <see cref="ProviderCardList"/>: made once when the step shows, then updated in place on every change of the wizard,
/// so a field the user types in is never made again. It follows the wizard only while it is in the window (Loaded to
/// Unloaded): the wizard and the app's view models outlive it. The styles come from the window's resources
/// (OnboardingWindow.xaml): SetupCardStyle, NoteStyle, CautionNoteStyle, CriticalNoteStyle, SuccessNoteStyle,
/// SuccessIconStyle, CautionIconStyle and PriceBadgeStyle.
/// </summary>
internal abstract class SetupStepView
{
    private bool _attached;

    protected SetupStepView(SetupWizardViewModel wizard, ResourceDictionary resources)
    {
        Wizard = wizard;
        Resources = resources;
        Root.Loaded += (_, _) => Attach();
        Root.Unloaded += (_, _) => Detach();
    }

    public UIElement Element => Root;

    protected StackPanel Root { get; } = new() { Spacing = 10 };

    internal SetupWizardViewModel Wizard { get; }

    internal ResourceDictionary Resources { get; }

    /// <summary>The controls are being set from the wizard: their change events are not the user's.</summary>
    internal bool Syncing { get; private set; }

    /// <summary>The window closed (or the app quits): nothing is shown or changed any more.</summary>
    internal bool Closing => Wizard.IsCompleted || Wizard.App.IsClosing;

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        Wizard.PropertyChanged += OnWizardChanged;
        OnAttached();
        Refresh();
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        Wizard.PropertyChanged -= OnWizardChanged;
        OnDetached();
    }

    private void OnWizardChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    /// <summary>Shows the wizard's state; the controls' change events are ignored meanwhile.</summary>
    protected void Refresh()
    {
        // A window closed without Unloaded lets go here.
        if (Closing)
        {
            Detach();
            return;
        }
        Syncing = true;
        try
        {
            Update();
        }
        finally
        {
            Syncing = false;
        }
    }

    protected abstract void Update();

    /// <summary>Subscribes to what the step follows besides the wizard.</summary>
    protected virtual void OnAttached()
    {
    }

    /// <summary>Lets go of it, and stops what runs (a key test).</summary>
    protected virtual void OnDetached()
    {
    }

    /// <summary>A row or group on the step's card (macOS <c>SetupCard</c>).</summary>
    internal Border Card(UIElement content) => new() { Style = (Style)Resources["SetupCardStyle"], Child = content };

    internal static TextBlock Heading(string text) => new()
    {
        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal TextBlock Note(string style, string text = "") => ProviderModelFields.Note(Resources, style, text);

    /// <summary>A grid with a wide first column and a column as wide as its content.</summary>
    internal static Grid TwoColumns(UIElement first, UIElement second)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(first);
        Grid.SetColumn((FrameworkElement)second, 1);
        grid.Children.Add(second);
        return grid;
    }

    /// <summary>Puts <paramref name="items"/> in <paramref name="combo"/> unless it already lists them.</summary>
    internal static void SetItems(ComboBox combo, IReadOnlyList<string> items)
    {
        if (combo.Items.Cast<string>().SequenceEqual(items)) return;
        combo.Items.Clear();
        foreach (var item in items) combo.Items.Add(item);
    }
}

/// <summary>
/// AI choices (macOS <c>AIChoicesStep</c>): the two shortcuts, then one row per AI feature with where it runs, what it
/// does, and what the picked mode means for the data and the bill.
/// </summary>
internal sealed class AIChoicesStep : SetupStepView
{
    /// <summary>A feature's row: its modes menu (the modes it lists) and its facts line.</summary>
    private sealed class Row(SetupFeature feature, ComboBox modes, TextBlock facts)
    {
        public SetupFeature Feature { get; } = feature;
        public ComboBox Modes { get; } = modes;
        public TextBlock Facts { get; } = facts;
        public IReadOnlyList<SetupMode> Shown { get; set; } = [];
    }

    private readonly List<Row> _rows = [];

    public AIChoicesStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        // Side by side, each as wide as half the card: a long translation wraps inside its button.
        var shortcuts = new Grid { ColumnSpacing = 8 };
        shortcuts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        shortcuts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var local = Shortcut(Loc.T("Everything on this computer"), wizard.PickEverythingLocal);
        var cloud = Shortcut(Loc.T("Cloud where it helps"), wizard.PickCloudWhereItHelps);
        Grid.SetColumn(cloud, 1);
        shortcuts.Children.Add(local);
        shortcuts.Children.Add(cloud);
        Root.Children.Add(shortcuts);
        foreach (var feature in Enum.GetValues<SetupFeature>()) Root.Children.Add(CreateRow(feature));
        Refresh();
    }

    private static Button Shortcut(string text, Action click)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private Border CreateRow(SetupFeature feature)
    {
        var title = SetupWizardViewModel.Title(feature);
        // A menu: three or four modes do not fit side by side.
        var modes = new ComboBox { MinWidth = 170, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(modes, title);
        var facts = Note("NoteStyle");
        var row = new Row(feature, modes, facts);
        modes.SelectionChanged += (_, _) =>
        {
            var index = modes.SelectedIndex;
            if (Syncing || Closing || index < 0 || index >= row.Shown.Count) return;
            Wizard.Pick(row.Shown[index], feature);
        };
        _rows.Add(row);
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(TwoColumns(Heading(title), modes));
        panel.Children.Add(new TextBlock { Text = Summary(feature), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(facts);
        AutomationProperties.SetName(panel, title);
        return Card(panel);
    }

    private static string Summary(SetupFeature feature) => feature switch
    {
        SetupFeature.Transcription => Loc.T("Turns the recording into text."),
        SetupFeature.Diarization => Loc.T("Labels who said what in the meeting audio."),
        SetupFeature.LiveTranscript => Loc.T("Shows the words while you record."),
        SetupFeature.SummaryChat => Loc.T("Writes summaries and answers questions about a meeting."),
        _ => Loc.T("Answers questions across all your meetings, using a search index of your transcripts."),
    };

    protected override void Update()
    {
        foreach (var row in _rows)
        {
            var modes = Wizard.Modes(row.Feature);
            if (!modes.SequenceEqual(row.Shown))
            {
                row.Shown = modes;
                SetItems(row.Modes, [.. modes.Select(SetupWizardViewModel.Title)]);
            }
            row.Modes.SelectedIndex = modes.ToList().IndexOf(Wizard.Choices[row.Feature].Mode);
            var facts = Facts(row.Feature);
            row.Facts.Text = facts ?? "";
            row.Facts.Visibility = Show(facts is not null);
        }
    }

    /// <summary>What the picked mode really does; nothing for a kept setup, which this row cannot tell.</summary>
    private string? Facts(SetupFeature feature)
    {
        var localText = Loc.T("Runs on this computer. Free, and nothing leaves this computer.");
        switch (Wizard.Choices[feature].Mode)
        {
            case SetupMode.Off:
                return Loc.T("Not used.");
            case SetupMode.Cloud:
                var config = Wizard.Config(Wizard.CloudProvider(feature));
                if (config?.Kind == ProviderKind.Cli) return Loc.T("Text is sent to the command-line tool's service and counts against your plan.");
                if (config is not null && ProviderInput.IsLoopback(config.BaseURL)) return localText;
                return feature is SetupFeature.SummaryChat or SetupFeature.LibraryChat
                    ? Loc.T("Transcript text is sent to the provider and uses tokens, which the provider bills.")
                    : Loc.T("Audio is uploaded to the provider, which bills per audio hour.");
            case SetupMode.Local:
                // A local host may be another computer on the network.
                if (LocalHost(feature) is { } host && !ProviderInput.IsLoopback(host.BaseURL))
                    return Loc.Format("Data sent to %@ leaves this PC.", Wizard.Name(host.Id));
                // Its answers come from the chat model, which gets the passages the index found.
                if (feature == SetupFeature.LibraryChat && Wizard.Choices.SummaryChat.Mode != SetupMode.Local)
                    return Loc.T("The index stays on this computer. Answers come from the model of Summaries and chat.");
                return localText;
            default:
                return null;
        }
    }

    /// <summary>The local host a Local row runs on.</summary>
    private ProviderConfig? LocalHost(SetupFeature feature)
    {
        switch (feature)
        {
            case SetupFeature.SummaryChat:
                return Wizard.Config(Wizard.LanguageModelID);
            case SetupFeature.LibraryChat:
                var embedder = Wizard.Choices.LibraryChat.ModelID;
                return Wizard.App.ProvidersModel.ProviderConfigs.FirstOrDefault(c =>
                    string.Equals(ModelCatalog.ApiEmbedderPrefix + c.Id, embedder, StringComparison.OrdinalIgnoreCase));
            default:
                return null;
        }
    }
}

/// <summary>
/// Cloud providers (macOS <c>CloudProvidersStep</c>): the provider of each Cloud row, then a card per provider in use with
/// its key (saved to the credential store only, through <see cref="SetupWizardViewModel.SaveTypedKeyAsync"/>), its Test
/// and the name of a model it has no default for.
/// </summary>
internal sealed class CloudProvidersStep : SetupStepView
{
    private readonly TextBlock _offline;
    private readonly StackPanel _rowsPanel = new() { Spacing = 8 };
    private readonly Border _rowsCard;
    private readonly StackPanel _cardsPanel = new() { Spacing = 10 };
    private readonly TextBlock _storeNote;
    private readonly Dictionary<SetupFeature, ProviderRow> _rows = [];
    private readonly Dictionary<string, ProviderCard> _cards = new(StringComparer.OrdinalIgnoreCase);
    private List<SetupFeature> _shownRows = [];
    private List<string> _shownCards = [];

    public CloudProvidersStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        _offline = Note("NoteStyle", Loc.T("Cloud and CLI providers are unavailable in offline mode."));
        Root.Children.Add(_offline);
        _rowsCard = Card(_rowsPanel);
        Root.Children.Add(_rowsCard);
        Root.Children.Add(_cardsPanel);
        _storeNote = Note("NoteStyle", Loc.T("The key is stored in your system's secure credential store, never in the settings file."));
        Root.Children.Add(_storeNote);
        // Settings › AI Providers › Cloud, on "Language models" (macOS).
        var more = new Button { Content = Loc.T("More in Settings") };
        more.Click += (_, _) =>
        {
            if (!Closing) Wizard.App.ShowSettings(SettingsSearch.Providers, ProvidersSettingsPage.CloudTab, "Language models");
        };
        Root.Children.Add(more);
        Refresh();
    }

    protected override void OnDetached()
    {
        // macOS: a test stops when its card goes away.
        foreach (var card in _cards.Values) card.Cancel();
    }

    protected override void Update()
    {
        _offline.Visibility = Show(Wizard.App.Settings.OfflineMode);

        var features = Enum.GetValues<SetupFeature>().Where(IsShown).ToList();
        if (!features.SequenceEqual(_shownRows))
        {
            _shownRows = features;
            _rowsPanel.Children.Clear();
            foreach (var feature in features)
            {
                if (!_rows.TryGetValue(feature, out var row)) _rows[feature] = row = new ProviderRow(this, feature);
                _rowsPanel.Children.Add(row.Element);
            }
        }
        _rowsCard.Visibility = Show(features.Count > 0);
        foreach (var feature in features) _rows[feature].Update();

        var configs = Wizard.CloudProviderIDs.Select(Wizard.Config).OfType<ProviderConfig>().ToList();
        List<string> ids = [.. configs.Select(c => c.Id)];
        if (!ids.SequenceEqual(_shownCards, StringComparer.OrdinalIgnoreCase))
        {
            _shownCards = ids;
            foreach (var id in _cards.Keys.Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                _cards[id].Cancel();
                _cards.Remove(id);
            }
            _cardsPanel.Children.Clear();
            foreach (var id in ids)
            {
                if (!_cards.TryGetValue(id, out var card)) _cards[id] = card = new ProviderCard(this, id);
                _cardsPanel.Children.Add(card.Element);
            }
        }
        foreach (var config in configs) _cards[config.Id].Update(config);
        _storeNote.Visibility = Show(configs.Any(CloudTranscription.NeedsKey));
    }

    /// <summary>Live shows under a cloud transcription also when it is Local: another provider may have just moved it there.</summary>
    private bool IsShown(SetupFeature feature) => Wizard.Choices[feature].Mode switch
    {
        SetupMode.Cloud => true,
        SetupMode.Local => feature == SetupFeature.LiveTranscript && Wizard.Choices.Transcription.Mode == SetupMode.Cloud,
        _ => false,
    };

    /// <summary>A Cloud row's provider menu; Live names the transcription's provider, which it streams to.</summary>
    private sealed class ProviderRow
    {
        private readonly CloudProvidersStep _step;
        private readonly SetupFeature _feature;
        private readonly ComboBox? _providers;
        private readonly TextBlock? _streamsTo;
        private List<string> _ids = [];

        public ProviderRow(CloudProvidersStep step, SetupFeature feature)
        {
            _step = step;
            _feature = feature;
            var title = SetupWizardViewModel.Title(feature);
            var label = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            if (feature == SetupFeature.LiveTranscript)
            {
                _streamsTo = step.Note("NoteStyle");
                _streamsTo.VerticalAlignment = VerticalAlignment.Center;
                Element = TwoColumns(label, _streamsTo);
                return;
            }
            var providers = new ComboBox { MinWidth = 170, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(providers, title);
            providers.SelectionChanged += (_, _) =>
            {
                var index = providers.SelectedIndex;
                if (_step.Syncing || _step.Closing || index < 0 || index >= _ids.Count) return;
                _step.Wizard.PickProvider(_ids[index], _feature);
            };
            _providers = providers;
            Element = TwoColumns(label, providers);
        }

        public Grid Element { get; }

        public void Update()
        {
            var wizard = _step.Wizard;
            var picked = wizard.CloudProvider(_feature);
            if (_streamsTo is not null)
            {
                _streamsTo.Text = picked is null ? SetupWizardViewModel.Title(SetupMode.Local) : wizard.Name(picked);
                return;
            }
            if (_providers is null) return;
            // A provider that is gone or can no longer do it stays listed while picked.
            List<string> ids = [.. wizard.ProvidersFor(_feature).Select(c => c.Id)];
            if (picked is not null && !ids.Contains(picked, StringComparer.OrdinalIgnoreCase)) ids.Add(picked);
            _ids = ids;
            SetItems(_providers, [.. ids.Select(wizard.Name)]);
            _providers.SelectedIndex = picked is null ? -1 : ids.FindIndex(id => string.Equals(id, picked, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// A provider in use (macOS <c>CloudProviderCard</c>): what it does, the price of its speech roles, the name of a model
    /// it has no default for, its key with Save (the full <c>ApiKeyCard</c> is Settings' own), and Test.
    /// </summary>
    private sealed class ProviderCard
    {
        private readonly CloudProvidersStep _step;
        private readonly string _id;
        private readonly TextBlock _name;
        private readonly TextBlock _roles;
        private readonly Border _price;
        private readonly TextBlock _priceText;
        private readonly StackPanel _textModel;
        private readonly TextBox _textModelBox = new();
        private readonly StackPanel _embeddingModel;
        private readonly TextBox _embeddingModelBox = new();
        private readonly StackPanel _keyPanel = new() { Spacing = 4 };
        private readonly PasswordBox _keyBox = new();
        private readonly Button _saveButton = new();
        private readonly StackPanel _savedLabel = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        private readonly HyperlinkButton? _getKeyLink;
        private readonly TextBlock _keyError;
        private readonly TextBlock _httpWarning;
        private readonly Button _testButton = new();
        private readonly ProgressRing _ring = SmallRing();
        private readonly TextBlock _ok;
        private readonly TextBlock _testError;
        private readonly TextBlock _noKey;
        private CancellationTokenSource? _testing;
        private ProviderConfig? _config;

        public ProviderCard(CloudProvidersStep step, string id)
        {
            _step = step;
            _id = id;
            var wizard = step.Wizard;
            var links = ApiKeysSettingsPage.ProviderLinks.TryGetValue(id, out var found) ? found : ((string Keys, string Models)?)null;

            _name = Heading("");
            _roles = step.Note("NoteStyle");
            var names = new StackPanel { Spacing = 2 };
            names.Children.Add(_name);
            names.Children.Add(_roles);
            _priceText = new TextBlock { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] };
            _price = new Border { Style = (Style)step.Resources["PriceBadgeStyle"], Child = _priceText };

            _textModel = ModelField(
                Loc.T("Text generation model"), _textModelBox,
                id == "azure" ? Loc.T("Deployment name") : Loc.T("Model id"), links?.Models, SetupFeature.SummaryChat);
            _embeddingModel = ModelField(
                Loc.T("Embedding model"), _embeddingModelBox, Loc.T("Embedding model id"), null, SetupFeature.LibraryChat);

            // The key (macOS APIKeyField): kept typed in the wizard, saved on Enter, on leaving the field, by Save, by
            // Test and by Continue; only "Saved" shows.
            AutomationProperties.SetName(_keyBox, Loc.T("API key"));
            _keyBox.Password = wizard.TypedKeys.GetValueOrDefault(id, "");
            _keyBox.PasswordChanged += (_, _) =>
            {
                if (_keyBox.Password.Length == 0) wizard.TypedKeys.Remove(_id);
                else wizard.TypedKeys[_id] = _keyBox.Password;
                UpdateSave();
                UpdateHttpWarning();
            };
            _keyBox.KeyDown += (_, e) =>
            {
                if (!IsEnter(e)) return;
                e.Handled = true;
                _ = SaveKeyAsync();
            };
            _keyBox.LostFocus += (_, _) => _ = SaveKeyAsync();
            _saveButton.Content = Loc.T("Save");
            _saveButton.Click += (_, _) => _ = SaveKeyAsync();
            _savedLabel.Children.Add(new FontIcon { Style = (Style)step.Resources["SuccessIconStyle"], Glyph = "\uE73E" });
            _savedLabel.Children.Add(step.Note("SuccessNoteStyle", Loc.T("Saved")));
            if (links is { } keyLinks) _getKeyLink = Link("Get a key", keyLinks.Keys);
            var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            status.Children.Add(_savedLabel);
            if (_getKeyLink is not null) status.Children.Add(_getKeyLink);
            _keyError = step.Note("CriticalNoteStyle");
            _keyError.Visibility = Visibility.Collapsed;
            _httpWarning = step.Note("CautionNoteStyle");
            _httpWarning.Visibility = Visibility.Collapsed;
            _keyPanel.Children.Add(step.Note("NoteStyle", Loc.T("API key")));
            _keyPanel.Children.Add(TwoColumns(_keyBox, _saveButton));
            _keyPanel.Children.Add(status);
            _keyPanel.Children.Add(_keyError);
            _keyPanel.Children.Add(_httpWarning);

            // Test (macOS TestButton): OK beside it or a short error below; Cancel while it runs.
            _testButton.Click += (_, _) => _ = TestAsync();
            _ok = step.Note("SuccessNoteStyle", Loc.T("OK"));
            _ok.Visibility = Visibility.Collapsed;
            _testError = step.Note("CriticalNoteStyle");
            _testError.Visibility = Visibility.Collapsed;
            _testError.MaxLines = 3;
            var test = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            test.Children.Add(_testButton);
            test.Children.Add(_ring);
            test.Children.Add(_ok);

            _noKey = step.Note("NoteStyle", Loc.T("No key yet: add one here or later in Settings › AI Providers."));

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(TwoColumns(names, _price));
            panel.Children.Add(_textModel);
            panel.Children.Add(_embeddingModel);
            panel.Children.Add(_keyPanel);
            panel.Children.Add(test);
            panel.Children.Add(_testError);
            panel.Children.Add(_noKey);
            Element = step.Card(panel);
        }

        public Border Element { get; }

        private SetupWizardViewModel Wizard => _step.Wizard;

        /// <summary>Whether the provider sends a key (macOS <c>CloudTranscription.needsKey</c>): its key field shows.</summary>
        private bool TakesKey => _config is { } config && CloudTranscription.NeedsKey(config);

        private List<SetupFeature> Roles =>
            [.. Enum.GetValues<SetupFeature>().Where(f => string.Equals(Wizard.CloudProvider(f), _id, StringComparison.OrdinalIgnoreCase))];

        /// <summary>A model name field, its label above it: in a label column, a long one would squeeze the field.</summary>
        private StackPanel ModelField(string label, TextBox box, string placeholder, string? modelsURL, SetupFeature feature)
        {
            box.PlaceholderText = placeholder;
            AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) =>
            {
                if (_step.Syncing || _step.Closing) return;
                Wizard.SetModelName(feature, box.Text);
            };
            var field = new StackPanel { Spacing = 4 };
            field.Children.Add(_step.Note("NoteStyle", label));
            field.Children.Add(modelsURL is null ? box : TwoColumns(box, Link("Browse models", modelsURL)));
            return field;
        }

        public void Update(ProviderConfig config)
        {
            _config = config;
            var name = Wizard.Name(config.Id);
            _name.Text = name;
            AutomationProperties.SetName(Element, name);
            var roles = Roles;
            _roles.Text = string.Join(", ", roles.Select(SetupWizardViewModel.Title));

            // The price of the speech roles (as the Settings card shows it).
            var price = config.Preset is { } preset ? TranscriptionSettingsPage.Prices.GetValueOrDefault(preset) : null;
            var speech = roles.Contains(SetupFeature.Transcription) || roles.Contains(SetupFeature.Diarization);
            // Gemini also bills its output.
            _priceText.Text = price is null ? "" : Loc.Format(config.Preset == "gemini" ? "%@ + output (approx.)" : "%@ (approx.)", price);
            _price.Visibility = Show(speech && price is not null);

            var textModel = roles.Contains(SetupFeature.SummaryChat) && Wizard.NeedsModelName(SetupFeature.SummaryChat);
            _textModel.Visibility = Show(textModel);
            if (textModel) ShowModelName(_textModelBox, SetupFeature.SummaryChat);
            var embeddingModel = roles.Contains(SetupFeature.LibraryChat) && Wizard.NeedsModelName(SetupFeature.LibraryChat);
            _embeddingModel.Visibility = Show(embeddingModel);
            if (embeddingModel) ShowModelName(_embeddingModelBox, SetupFeature.LibraryChat);

            _keyPanel.Visibility = Show(TakesKey);
            var saved = Wizard.App.ProvidersModel.HasApiKey(_id);
            _savedLabel.Visibility = Show(saved);
            if (_getKeyLink is not null) _getKeyLink.Visibility = Show(!saved);
            _keyBox.PlaceholderText = saved ? Loc.T("Enter a new key to replace it") : Loc.T("Paste the key, then Save");
            UpdateSave();
            UpdateHttpWarning();
            if (_testing is null) _testButton.Content = TestTitle;
            _noKey.Visibility = Show(TakesKey && !Wizard.Context.IsUsable(_id) && !Wizard.App.Settings.OfflineMode);
        }

        /// <summary>The model name the wizard holds; a field the user is typing in keeps its own text.</summary>
        private void ShowModelName(TextBox box, SetupFeature feature)
        {
            if (box.FocusState == FocusState.Unfocused) SetText(box, Wizard.Choices[feature].ModelID ?? "");
        }

        private string TestTitle => _config?.Kind == ProviderKind.Cli ? Loc.T("Test (uses your subscription)") : Loc.T("Test");

        /// <summary>Save is on while a key is typed and no test runs.</summary>
        private void UpdateSave() => _saveButton.IsEnabled = _testing is null && !string.IsNullOrWhiteSpace(_keyBox.Password);

        /// <summary>The key would go unencrypted to another machine (as Settings' <c>UpdateHttpWarning</c>): say so under it.</summary>
        private void UpdateHttpWarning()
        {
            if (_config is not { } config) return;
            var sendsKey = Wizard.App.ProvidersModel.HasApiKey(_id) || _keyBox.Password.Length > 0;
            var clear = ProviderInput.SendsKeyInClear(config, sendsKey);
            _httpWarning.Visibility = Show(clear);
            if (clear && Uri.TryCreate(config.BaseURL.Trim(), UriKind.Absolute, out var url))
            {
                _httpWarning.Text = Loc.Format("The API key is sent unencrypted over http to %@. Use https, or a host on this PC.", url.Host);
            }
        }

        /// <summary>Stops the test, its ring with it.</summary>
        public void Cancel()
        {
            _testing?.Cancel();
            _ring.IsActive = false;
            _ring.Visibility = Visibility.Collapsed;
        }

        /// <summary>Saves the typed key (nothing when blank) and clears the field; false, with the error shown, when refused.</summary>
        private async Task<bool> SaveKeyAsync()
        {
            var text = _keyBox.Password;
            if (string.IsNullOrWhiteSpace(text)) return true;
            var error = await Wizard.SaveTypedKeyAsync(_id);
            if (_step.Closing) return false;
            if (error is null && _keyBox.Password == text) _keyBox.Password = "";
            _keyError.Text = error ?? "";
            _keyError.Visibility = Show(error is not null);
            UpdateSave();
            UpdateHttpWarning();
            return error is null;
        }

        /// <summary>
        /// Test (macOS <c>CloudProviderCard.testButton</c>): a typed key is saved first and is the one tested. A
        /// speech-to-text API checks its key with a free GET that uploads no audio; the other APIs list their models; a
        /// CLI answers a one-word prompt with the model typed here. Cancel while it runs.
        /// </summary>
        private async Task TestAsync()
        {
            if (_testing is { } running)
            {
                running.Cancel();
                return;
            }
            _ok.Visibility = _testError.Visibility = Visibility.Collapsed;
            if (TakesKey && !await SaveKeyAsync()) return;
            if (_step.Closing || Wizard.Config(_id) is not { } config) return;
            if (Roles.Contains(SetupFeature.SummaryChat) && Wizard.Choices.SummaryChat.ModelID is { } model)
            {
                config = ProvidersViewModel.Copy(config);
                config.DefaultModel = model;
            }
            var providers = Wizard.App.ProvidersModel;
            using var cancellation = _testing = new CancellationTokenSource();
            SetTesting(true);
            string? error = null;
            var ok = false;
            try
            {
                if (config.Kind == ProviderKind.SpeechToText) await providers.TestSpeechKeyAsync(config, cancellation.Token);
                else await providers.TestAsync(config, cancellation.Token);
                ok = true;
            }
            catch (Exception e) when (!cancellation.IsCancellationRequested)
            {
                error = ErrorMessage(e, config);
            }
            catch (Exception)
            {
                // Cancelled: no result.
            }
            _testing = null;
            if (_step.Closing) return;
            SetTesting(false);
            _ok.Visibility = Show(ok);
            _testError.Text = error ?? "";
            _testError.Visibility = Show(error is not null);
        }

        private void SetTesting(bool testing)
        {
            _testButton.Content = testing ? Loc.T("Cancel") : TestTitle;
            _ring.IsActive = testing;
            _ring.Visibility = Show(testing);
            UpdateSave();
        }
    }
}

/// <summary>
/// Built-in models (macOS <c>BuiltInModelsStep</c>): every model of each kind that runs here, picked with a click for a
/// feature on this computer. Nothing downloads by itself, nothing is written before Continue, and Continue never waits
/// for a download. Its rows follow the downloads themselves (<see cref="ProvidersViewModel.LocalModelStatesChanged"/>,
/// <see cref="ModelsViewModel.StatesChanged"/>), updated in place; a section lists its rows again only when its models
/// change.
/// </summary>
internal sealed class BuiltInModelsStep : SetupStepView
{
    private readonly TextBlock _downloadsNote;
    private readonly List<Section> _sections = [];

    public BuiltInModelsStep(SetupWizardViewModel wizard, ResourceDictionary resources) : base(wizard, resources)
    {
        Root.Children.Add(new TextBlock
        {
            Text = Loc.T("These models run on this computer: nothing is sent, and each one is downloaded once."),
            TextWrapping = TextWrapping.Wrap,
        });
        // Always laid out, so the rows do not move when a download starts.
        _downloadsNote = Note("NoteStyle", Loc.T("Downloads continue in the background. You can go on now."));
        Root.Children.Add(_downloadsNote);
        foreach (var feature in SetupWizardViewModel.BuiltInModelFeatures)
        {
            var section = new Section(this, feature);
            _sections.Add(section);
            Root.Children.Add(section.Element);
        }
        Refresh();
    }

    protected override void OnAttached()
    {
        Wizard.App.ProvidersModel.LocalModelStatesChanged += Refresh;
        Wizard.App.ModelsModel.StatesChanged += Refresh;
    }

    protected override void OnDetached()
    {
        Wizard.App.ProvidersModel.LocalModelStatesChanged -= Refresh;
        Wizard.App.ModelsModel.StatesChanged -= Refresh;
    }

    protected override void Update()
    {
        foreach (var section in _sections) section.Update();
        var downloads = Wizard.App.Downloads;
        var downloading = SetupWizardViewModel.BuiltInModelFeatures.SelectMany(Wizard.BuiltInModelIDs).Any(downloads.ContainsKey);
        _downloadsNote.Opacity = downloading ? 1 : 0;
        AutomationProperties.SetAccessibilityView(_downloadsNote,
            downloading ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }

    /// <summary>A kind of model (macOS <c>BuiltInModelSection</c>): what it is for, whether the answer uses it, then its models.</summary>
    private sealed class Section
    {
        private readonly BuiltInModelsStep _step;
        private readonly SetupFeature _feature;
        private readonly TextBlock _note;
        private readonly TextBlock _noModel;
        private readonly StackPanel _rowsPanel = new() { Spacing = 6 };
        private readonly Dictionary<string, ModelRow> _rows = new(StringComparer.OrdinalIgnoreCase);
        private List<string> _shown = [];

        public Section(BuiltInModelsStep step, SetupFeature feature)
        {
            _step = step;
            _feature = feature;
            var title = SetupWizardViewModel.Title(feature);
            var panel = new StackPanel { Spacing = 6 };
            AutomationProperties.SetName(panel, title);
            // "More in Settings": Settings › AI Providers › Local AI, on the models of this kind (every kind has its list
            // there on Windows and Linux).
            var more = new Button { Content = Loc.T("More in Settings"), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(more, Loc.Format("%@: %@", title, Loc.T("More in Settings")));
            more.Click += (_, _) =>
            {
                if (!_step.Closing) _step.Wizard.OpenLocalModels(_feature);
            };
            panel.Children.Add(TwoColumns(Heading(title), more));
            panel.Children.Add(new TextBlock { Text = Summary(feature), TextWrapping = TextWrapping.Wrap });
            _note = step.Note("NoteStyle");
            panel.Children.Add(_note);
            _noModel = step.Note("NoteStyle", Loc.T("No AI model"));
            panel.Children.Add(_noModel);
            panel.Children.Add(_rowsPanel);
            Element = step.Card(panel);
        }

        public Border Element { get; }

        /// <summary>What its models are, and why they are needed (macOS <c>modelsSummary</c>).</summary>
        private static string Summary(SetupFeature feature) => feature switch
        {
            SetupFeature.Transcription =>
                Loc.T("Turns speech into text, for transcripts and the live transcript. Needed when you don't use a cloud provider."),
            SetupFeature.Diarization => Loc.T("Tells the voices apart so the transcript shows who said what."),
            SetupFeature.SummaryChat => Loc.T("Writes summaries and answers your questions about meetings."),
            _ => Loc.T("Builds the search index that Library chat uses to find the right meetings."),
        };

        public void Update()
        {
            var note = Note();
            _note.Text = note ?? "";
            _note.Visibility = Show(note is not null);
            var ids = _step.Wizard.BuiltInModelIDs(_feature).ToList();
            _noModel.Visibility = Show(ids.Count == 0);
            if (!ids.SequenceEqual(_shown, StringComparer.OrdinalIgnoreCase))
            {
                _shown = ids;
                foreach (var gone in _rows.Keys.Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList())
                {
                    _rows.Remove(gone);
                }
                _rowsPanel.Children.Clear();
                foreach (var id in ids)
                {
                    if (!_rows.TryGetValue(id, out var row)) _rows[id] = row = new ModelRow(_step, _feature, id);
                    _rowsPanel.Children.Add(row.Element);
                }
            }
            foreach (var id in ids) _rows[id].Update();
        }

        /// <summary>Why its models cannot be picked; nothing for a kept setup, which this step cannot tell.</summary>
        private string? Note()
        {
            var choices = _step.Wizard.Choices;
            switch (choices[_feature].Mode)
            {
                case SetupMode.Cloud or SetupMode.Off:
                    if (_feature != SetupFeature.Transcription) return Loc.T("Not used by your choices.");
                    // Under a cloud transcription, a Local live transcript runs on one of these.
                    return choices.LiveTranscript.Mode switch
                    {
                        SetupMode.Local => Loc.T("Used only by the live transcript."),
                        SetupMode.Keep => null,
                        _ => Loc.T("Not used by your choices."),
                    };
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// A model, a local host or a local host's embedder (macOS <c>BuiltInModelRow</c>): its radio button picks it while
    /// the feature runs on this computer; Download and Cancel stay outside it. Not Settings' model row, whose Set default
    /// and Delete change the settings and the disk behind the answer. Made once per model, updated in place.
    /// </summary>
    private sealed class ModelRow
    {
        private readonly BuiltInModelsStep _step;
        private readonly SetupFeature _feature;
        private readonly string _id;
        private readonly ModelEntry? _entry;
        private readonly RadioButton _radio;
        private readonly TextBlock _radioName;
        private readonly TextBlock _plainName;
        private readonly ProgressBar _progress = new() { Width = 90, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _percent;
        private readonly Button _cancel = new();
        private readonly TextBlock _status;
        private readonly StackPanel _installed = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        private readonly Button _download = new();
        private readonly StackPanel? _memoryWarning;
        private readonly TextBlock _unsupported;
        private readonly TextBlock _error;
        private string? _name;

        public ModelRow(BuiltInModelsStep step, SetupFeature feature, string id)
        {
            _step = step;
            _feature = feature;
            _id = id;
            _entry = ModelCatalog.Entry(id);

            _radioName = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            _radio = new RadioButton
            {
                GroupName = $"SetupModel{feature}",
                Content = _radioName,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // A pick that changes nothing (the row in use) raises no change: the radio button is set back at once.
            _radio.Click += (_, _) =>
            {
                if (_step.Syncing || _step.Closing) return;
                _step.Wizard.PickModel(_id, _feature);
                _step.Refresh();
            };
            _plainName = new TextBlock
            {
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // The name on one line, cut short with its tooltip; the size beside it.
            var title = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            title.Children.Add(_radio);
            title.Children.Add(_plainName);
            if (_entry is { Repo: not null } sized)
            {
                var badge = new Border
                {
                    Style = (Style)step.Resources["PriceBadgeStyle"],
                    Child = new TextBlock
                    {
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Text = ModelsViewModel.SizeText(sized.DiskMB),
                    },
                };
                Grid.SetColumn(badge, 1);
                title.Children.Add(badge);
            }

            _percent = step.Note("NoteStyle");
            _percent.VerticalAlignment = VerticalAlignment.Center;
            _cancel.Content = Loc.T("Cancel");
            _cancel.Click += (_, _) =>
            {
                if (_step.Closing || _entry is not { } entry) return;
                if (IsSpeech) _step.Wizard.App.ModelsModel.CancelDownload(entry);
                else _step.Wizard.App.ProvidersModel.CancelLocalModelDownload(entry);
            };
            _status = step.Note("NoteStyle");
            _status.VerticalAlignment = VerticalAlignment.Center;
            _installed.Children.Add(new FontIcon { Style = (Style)step.Resources["SuccessIconStyle"], Glyph = "\uE73E" });
            _installed.Children.Add(step.Note("SuccessNoteStyle", Loc.T("Installed")));
            _download.Content = Loc.T("Download");
            _download.Click += (_, _) =>
            {
                if (_step.Closing || _entry is not { } entry) return;
                if (IsSpeech) _step.Wizard.App.ModelsModel.Download(entry);
                else _step.Wizard.App.ProvidersModel.DownloadLocalModel(entry);
            };
            var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            foreach (var part in new UIElement[] { _progress, _percent, _cancel, _status, _installed, _download })
            {
                part.Visibility = Visibility.Collapsed;
                state.Children.Add(part);
            }

            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(TwoColumns(title, state));
            if (_entry is { } memory && ModelsViewModel.NeedsMuchMemory(memory))
            {
                _memoryWarning = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                _memoryWarning.Children.Add(new FontIcon { Style = (Style)step.Resources["CautionIconStyle"], Glyph = "\uE7BA" });
                _memoryWarning.Children.Add(step.Note("CautionNoteStyle", Loc.T("Needs more than half of this PC's memory.")));
                panel.Children.Add(_memoryWarning);
            }
            _unsupported = step.Note("CautionNoteStyle");
            panel.Children.Add(_unsupported);
            _error = step.Note("CriticalNoteStyle");
            _error.MaxLines = 3;
            panel.Children.Add(_error);
            Element = panel;
        }

        public StackPanel Element { get; }

        private SetupWizardViewModel Wizard => _step.Wizard;

        private bool IsSpeech => _entry?.Kind is ModelKind.Asr or ModelKind.Diarization;

        /// <summary>A local host's embedder (<c>api:&lt;host id&gt;</c>) by its host's name.</summary>
        private string Name => _id.StartsWith(ModelCatalog.ApiEmbedderPrefix, StringComparison.Ordinal)
            ? Wizard.Name(_id[ModelCatalog.ApiEmbedderPrefix.Length..])
            : Wizard.Name(_id);

        /// <summary>
        /// Whether Settings lists it on this computer: not a model kept from another OS (an engine with no runtime here, a
        /// macOS-only id), nor Phi Silica where it cannot run. A local host, and its embedder, while it is set up.
        /// </summary>
        private bool IsOffered
        {
            get
            {
                if (_entry is not { } entry)
                {
                    var host = _id.StartsWith(ModelCatalog.ApiEmbedderPrefix, StringComparison.Ordinal)
                        ? _id[ModelCatalog.ApiEmbedderPrefix.Length..]
                        : _id;
                    return Wizard.Config(host) is not null;
                }
                return entry.Kind switch
                {
                    ModelKind.Asr or ModelKind.Diarization => Wizard.App.ModelsModel.Entries.Contains(entry),
                    ModelKind.Embedding => ModelCatalog.Embedding.Contains(entry),
                    _ => Wizard.Context.LanguageModelIDs.Contains(entry.Id),
                };
            }
        }

        public void Update()
        {
            // "Whisper Small: Download": each row has the same buttons.
            var name = Name;
            if (name != _name)
            {
                _name = name;
                _radioName.Text = _plainName.Text = name;
                ToolTipService.SetToolTip(_radio, name);
                ToolTipService.SetToolTip(_plainName, name);
                AutomationProperties.SetName(_radio, name);
                AutomationProperties.SetName(_progress, name);
                AutomationProperties.SetName(_cancel, Loc.Format("%@: %@", name, Loc.T("Cancel")));
                AutomationProperties.SetName(_download, Loc.Format("%@: %@", name, Loc.T("Download")));
            }

            var offered = IsOffered;
            ModelRowState? state = _entry is not { } entry || entry.Repo is null ? null
                : IsSpeech ? Wizard.App.ModelsModel.State(entry)
                : Wizard.App.ProvidersModel.LocalModelState(entry);

            // A radio mark while the feature runs on this computer; a click picks it where it can run (as Settings'
            // Download and Set default decide).
            var local = Wizard.Choices[_feature].Mode == SetupMode.Local;
            var picked = local && string.Equals(Wizard.UsedModelID(_feature), _id, StringComparison.OrdinalIgnoreCase);
            _radio.Visibility = Show(local);
            _plainName.Visibility = Show(!local);
            _radio.IsEnabled = offered && state?.UnsupportedNote is null;
            if (_radio.IsChecked != picked) _radio.IsChecked = picked;

            var downloading = state?.Download is not null;
            _progress.Visibility = _percent.Visibility = _cancel.Visibility = Show(downloading);
            if (state?.Download is { } fraction)
            {
                _progress.Value = fraction;
                _percent.Text = fraction.ToString("P0", CultureInfo.CurrentCulture);
            }
            var installed = state?.IsInstalled == true;
            _installed.Visibility = Show(!downloading && installed);
            _download.Visibility = Show(state is not null && !downloading && !installed && offered);
            _download.IsEnabled = state?.CanDownload == true;
            var status = Status(offered);
            _status.Text = status ?? "";
            _status.Visibility = Show(status is not null);
            _unsupported.Text = state?.UnsupportedNote ?? "";
            _unsupported.Visibility = Show(state?.UnsupportedNote is not null);
            _error.Text = state?.Error ?? "";
            _error.Visibility = Show(state?.Error is not null);
        }

        /// <summary>A system model's state (Phi Silica): it needs no download. Nothing for the others.</summary>
        private string? Status(bool offered)
        {
            if (_entry is not { Repo: null } entry || !offered) return null;
            string? why = null;
#if !HAS_UNO
            why = Wizard.App.ProvidersModel.WindowsAI?.Reason;
#endif
            return why is not null ? Loc.T(why)
                : Wizard.Context.InstalledModelIDs.Contains(entry.Id) ? Loc.T("Built in")
                : Loc.T("Available");
        }
    }
}
