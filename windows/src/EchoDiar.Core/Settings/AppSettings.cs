using System.Text.Json;
using System.Text.Json.Serialization;
using EchoDiar.Core.Calendar;
using EchoDiar.Core.Json;
using EchoDiar.Core.Models;

namespace EchoDiar.Core.Settings;

/// <summary>
/// The <c>settings.json</c> file format, version 1, shared with macOS. Every key is optional when read; property
/// defaults are the read defaults of Swift's <c>init(from:)</c>, and the clamps and shortcut resets apply only when
/// read (as in Swift). Keys this type does not model (the macOS-only Carbon <c>globalHotKey</c>,
/// <c>globalPauseHotKey</c> and <c>globalMarkHotKey</c>, keys of newer builds) are kept in <see cref="Extra"/> and
/// written back unchanged.
/// </summary>
public sealed record AppSettings : IJsonOnDeserializing, IJsonOnDeserialized
{
    /// <summary>
    /// The Windows catalog's default embedder (macOS: <c>mlx-qwen3-embedding-0.6b</c>). Only a missing key gets it:
    /// a macOS id read from <c>settings.json</c> is kept as is, and each OS treats the other's id as unknown.
    /// </summary>
    public const string DefaultEmbeddingModelID = "gguf-qwen3-embedding-0.6b";
    public static readonly (int Min, int Max) AutoDeleteDaysRange = (1, 3650);
    public static readonly (int Min, int Max) SpeakerCountHintRange = (1, 20);
    /// <summary>Chat context sizes offered in Settings, besides 0 (the whole chat).</summary>
    public static readonly IReadOnlyList<int> ChatContextOptions = [4, 10, 20, 50];
    /// <summary>Idle times offered in Settings; a hand-edited value is clamped to <see cref="ModelIdleMinutesRange"/>.</summary>
    public static readonly IReadOnlyList<int> ModelIdleMinutesOptions = [1, 2, 5, 10];
    public static readonly (int Min, int Max) ModelIdleMinutesRange = (1, 60);
    /// <summary>Screen recording frame rates offered in Settings; a hand-edited other value reads as 15.</summary>
    public static readonly IReadOnlyList<int> ScreenFPSOptions = [15, 20, 30, 60];
    public static readonly (double Min, double Max) ScreenQualityRange = (0.4, 0.95);
    public static readonly (double Min, double Max) NotesPanelFractionRange = (0.2, 0.8);

    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("launchAtLogin")] public bool LaunchAtLogin { get; set; }
    /// <summary>A language code, or "auto" to detect it.</summary>
    [JsonPropertyName("defaultLanguage")] public string DefaultLanguage { get; set; } = "auto";
    /// <summary>Languages picked for recordings and re-transcriptions, most recent first, at most 5.</summary>
    [JsonPropertyName("recentLanguages")] public List<string> RecentLanguages { get; set; } = [];
    /// <summary>Total AAC bitrate of the compressed 2-channel <c>audio.m4a</c>.</summary>
    [JsonPropertyName("compressionBitrateKbps")] public int CompressionBitrateKbps { get; set; } = 64;
    [JsonPropertyName("keepUncompressedAudio")] public bool KeepUncompressedAudio { get; set; }
    /// <summary>Start recordings in <see cref="LastRecordingLanguage"/> instead of <see cref="DefaultLanguage"/>.</summary>
    [JsonPropertyName("rememberRecordingLanguage")] public bool RememberRecordingLanguage { get; set; }
    /// <summary>
    /// The language last picked from the record button's menu while <see cref="RememberRecordingLanguage"/> is on (a
    /// code or "auto"); kept, but ignored, once it is turned off.
    /// </summary>
    [JsonPropertyName("lastRecordingLanguage")] public string? LastRecordingLanguage { get; set; }
    [JsonPropertyName("playbackChannels")] public PlaybackChannels PlaybackChannels { get; set; } = PlaybackChannels.Mixed;
    [JsonPropertyName("onboardingCompleted")] public bool OnboardingCompleted { get; set; }
    /// <summary>Minutes a loaded on-device model may go unused before it is freed.</summary>
    [JsonPropertyName("modelIdleMinutes")] public int ModelIdleMinutes { get; set; } = 2;
    /// <summary>Catalog id of the ASR engine, or <c>cloud:&lt;provider id&gt;</c>; null = the catalog default.</summary>
    [JsonPropertyName("defaultASRModelID")] public string? DefaultASRModelID { get; set; }
    /// <summary>Catalog diarization id, or <c>cloud:&lt;provider id&gt;</c>; null = the catalog default.</summary>
    [JsonPropertyName("defaultDiarizerModelID")] public string? DefaultDiarizerModelID { get; set; }
    /// <summary>Configured AI providers; their API keys are in the credential store, never here.</summary>
    [JsonPropertyName("providers")] public List<ProviderConfig> Providers { get; set; } = [];
    /// <summary><c>&lt;provider id&gt;@&lt;scheme://host[:port]&gt;</c> confirmed for cloud transcription.</summary>
    [JsonPropertyName("cloudSTTConfirmed")] public List<string> CloudSTTConfirmed { get; set; } = [];
    [JsonPropertyName("defaultAIProviderID")] public string? DefaultAIProviderID { get; set; }
    /// <summary>Model for <see cref="DefaultAIProviderID"/>; null = that config's default model.</summary>
    [JsonPropertyName("defaultAIModel")] public string? DefaultAIModel { get; set; }
    /// <summary>Provider config id for summaries (and automatic catch-ups); null = Automatic.</summary>
    [JsonPropertyName("summaryAIProviderID")] public string? SummaryAIProviderID { get; set; }
    /// <summary>Model for <see cref="SummaryAIProviderID"/>; null = that config's default model.</summary>
    [JsonPropertyName("summaryAIModel")] public string? SummaryAIModel { get; set; }
    /// <summary>Provider config id for chat, library chat and chat titles; null = Automatic.</summary>
    [JsonPropertyName("chatAIProviderID")] public string? ChatAIProviderID { get; set; }
    /// <summary>Model for <see cref="ChatAIProviderID"/>; null = that config's default model.</summary>
    [JsonPropertyName("chatAIModel")] public string? ChatAIModel { get; set; }
    /// <summary>Provider config id or in-app model id for organizing meetings (titles, tags, folders after
    /// transcription); null = none picked (organizing never runs).</summary>
    [JsonPropertyName("organizeAIProviderID")] public string? OrganizeAIProviderID { get; set; }
    /// <summary>Model for <see cref="OrganizeAIProviderID"/>; null = that config's default model.</summary>
    [JsonPropertyName("organizeAIModel")] public string? OrganizeAIModel { get; set; }
    /// <summary>After transcription, the Organize model names the meeting.</summary>
    [JsonPropertyName("organizeNamesMeetings")] public bool OrganizeNamesMeetings { get; set; }
    /// <summary>An AI title starts with the meeting's date.</summary>
    [JsonPropertyName("organizeTitleDate")] public bool OrganizeTitleDate { get; set; }
    /// <summary>After transcription, the Organize model tags the meeting.</summary>
    [JsonPropertyName("organizeTagsMeetings")] public bool OrganizeTagsMeetings { get; set; }
    /// <summary>The Organize model may create tags; off = it picks only existing ones.</summary>
    [JsonPropertyName("organizeCreatesTags")] public bool OrganizeCreatesTags { get; set; } = true;
    /// <summary>After transcription, the Organize model files the meeting in a folder.</summary>
    [JsonPropertyName("organizeFilesMeetings")] public bool OrganizeFilesMeetings { get; set; }
    /// <summary>
    /// The folder every new meeting (recording or imported file) goes into; null = none (unfiled). Ignored while
    /// <see cref="OrganizeFilesMeetings"/> is on. See <see cref="Model.LibraryFolders.FolderForNewMeeting"/>.
    /// </summary>
    [JsonPropertyName("defaultFolderID")] public Guid? DefaultFolderID { get; set; }
    /// <summary>Catch-up provider while recording: a provider config id outside the app (never an in-app model); empty =
    /// automatic (the AI tab provider when it is not in-app, else the first configured one).</summary>
    [JsonPropertyName("catchUpProviderID")] public string CatchUpProviderID { get; set; } = "";
    /// <summary>Model for the catch-up provider; empty = automatic (that provider's model).</summary>
    [JsonPropertyName("catchUpModel")] public string CatchUpModel { get; set; } = "";
    /// <summary>Each catch-up summarizes the recording from the start, instead of building on the previous one.</summary>
    [JsonPropertyName("catchUpFromStart")] public bool CatchUpFromStart { get; set; }
    /// <summary>Length of summaries.</summary>
    [JsonPropertyName("summaryLength")] public AnswerLength SummaryLength { get; set; } = AnswerLength.Concise;
    /// <summary>The user's own summary templates (built-ins are in code, <see cref="SummaryTemplate.BuiltIns"/>).</summary>
    [JsonPropertyName("summaryTemplates")] public List<SummaryTemplate> SummaryTemplates { get; set; } = [];
    /// <summary>The template a summary is made with unless another is picked: a built-in or user template id.</summary>
    [JsonPropertyName("defaultSummaryTemplateID")] public string DefaultSummaryTemplateID { get; set; } = SummaryTemplate.GeneralID;
    /// <summary>The user's own saved prompts, shown as chips above the Chat tab's question (the built-ins are in the app).</summary>
    [JsonPropertyName("savedPrompts")] public List<SavedPrompt> SavedPrompts { get; set; } = [];
    /// <summary>Length of answers in the Chat tab and Library chat.</summary>
    [JsonPropertyName("chatLength")] public AnswerLength ChatLength { get; set; } = AnswerLength.Concise;
    /// <summary>Length of catch-ups and of answers in the Chat tab while recording.</summary>
    [JsonPropertyName("catchUpLength")] public AnswerLength CatchUpLength { get; set; } = AnswerLength.Concise;
    /// <summary>The user's own system prompts, one per AI feature, each replacing the built-in one while on.</summary>
    [JsonPropertyName("customPrompts")] public CustomPrompts CustomPrompts { get; set; } = new();
    [JsonPropertyName("summaryLanguage")] public string SummaryLanguage { get; set; } = "auto";
    /// <summary>Earlier chat messages sent with each question; 0 = the whole chat.</summary>
    [JsonPropertyName("chatContextMessages")] public int ChatContextMessages { get; set; } = 10;
    [JsonPropertyName("ragEnabled")] public bool RagEnabled { get; set; }
    /// <summary>An embedding catalog id, <c>apple-nl</c>, or <c>api:&lt;provider id&gt;</c>.</summary>
    [JsonPropertyName("embeddingModelID")] public string EmbeddingModelID { get; set; } = DefaultEmbeddingModelID;
    [JsonPropertyName("embeddingAPIModel")] public string EmbeddingAPIModel { get; set; } = "";
    [JsonPropertyName("cloudEmbeddingConfirmed")] public List<string> CloudEmbeddingConfirmed { get; set; } = [];
    /// <summary>The WASAPI endpoint ID of the recording microphone (a Core Audio UID on macOS); null = the default input.</summary>
    [JsonPropertyName("micDeviceUID")] public string? MicDeviceUID { get; set; }
    [JsonPropertyName("meetingDetection")] public bool MeetingDetection { get; set; } = true;
    /// <summary>By lowercase exe name (a bundle ID on macOS); a missing entry asks.</summary>
    [JsonPropertyName("perAppBehavior")] public Dictionary<string, MeetingBehavior> PerAppBehavior { get; set; } = [];
    /// <summary>Where the floating pill was dragged, by monitor device interface name (a display UUID on macOS).</summary>
    [JsonPropertyName("pillPositions")] public Dictionary<string, PillPosition> PillPositions { get; set; } = [];
    [JsonPropertyName("showPill")] public bool ShowPill { get; set; } = true;
    [JsonPropertyName("hidePillWhenAppActive")] public bool HidePillWhenAppActive { get; set; }
    [JsonPropertyName("showPillInScreenCaptures")] public bool ShowPillInScreenCaptures { get; set; }
    [JsonPropertyName("attachPillToWindow")] public bool AttachPillToWindow { get; set; }
    /// <summary>From the meeting window's top-right corner; null = just inside it.</summary>
    [JsonPropertyName("pillWindowOffset")] public PillPosition? PillWindowOffset { get; set; }
    [JsonPropertyName("pillSize")] public PillSize PillSize { get; set; } = PillSize.Medium;
    [JsonPropertyName("endMonitor")] public MeetingEndMonitorConfiguration EndMonitor { get; set; } = new();
    /// <summary>Post an OS notification with "Stop now" / "Keep recording" when the meeting-ended prompt shows.</summary>
    [JsonPropertyName("endPromptNotification")] public bool EndPromptNotification { get; set; } = true;
    [JsonPropertyName("routeChangeBehavior")] public RouteChangeBehavior RouteChangeBehavior { get; set; } = RouteChangeBehavior.Ask;
    /// <summary>Calendar auto-record: trigger mode, watched calendars, event-end stop and skipped occurrences.</summary>
    [JsonPropertyName("calendar")] public CalendarScheduler.Configuration Calendar { get; set; } = new();
    [JsonPropertyName("autoTranscribe")] public bool AutoTranscribe { get; set; } = true;
    [JsonPropertyName("transcribeWhileRecording")] public bool TranscribeWhileRecording { get; set; } = true;
    /// <summary>Expected speakers on the system channel, 1...20; null = detect.</summary>
    [JsonPropertyName("speakerCountHint")] public int? SpeakerCountHint { get; set; }
    [JsonPropertyName("diarization")] public bool Diarization { get; set; }
    [JsonPropertyName("deferTranscriptionWhenConstrained")] public bool DeferTranscriptionWhenConstrained { get; set; } = true;
    [JsonPropertyName("autoDeleteEnabled")] public bool AutoDeleteEnabled { get; set; }
    /// <summary>Age in days, 1...3650, after which auto-delete applies.</summary>
    [JsonPropertyName("autoDeleteAfterDays")] public int AutoDeleteAfterDays { get; set; } = 90;
    [JsonPropertyName("autoDeleteMode")] public RetentionMode AutoDeleteMode { get; set; } = RetentionMode.AudioOnly;
    [JsonPropertyName("deleteAudioAfterTranscription")] public bool DeleteAudioAfterTranscription { get; set; }
    [JsonPropertyName("deleteWithoutConfirmation")] public bool DeleteWithoutConfirmation { get; set; }
    /// <summary>Windows-only record start/stop shortcut (macOS keeps its Carbon <c>globalHotKey</c> in <see cref="Extra"/>).</summary>
    [JsonPropertyName("globalHotKeyWindows")] public WindowsHotKey GlobalHotKeyWindows { get; set; } = WindowsHotKey.DefaultRecord;
    [JsonPropertyName("globalHotKeyEnabled")] public bool GlobalHotKeyEnabled { get; set; } = true;
    /// <summary>Windows-only pause/resume shortcut.</summary>
    [JsonPropertyName("globalPauseHotKeyWindows")] public WindowsHotKey GlobalPauseHotKeyWindows { get; set; } = WindowsHotKey.DefaultPause;
    [JsonPropertyName("globalPauseHotKeyEnabled")] public bool GlobalPauseHotKeyEnabled { get; set; } = true;
    /// <summary>Windows-only Mark moment shortcut (macOS keeps its Carbon <c>globalMarkHotKey</c> in <see cref="Extra"/>).</summary>
    [JsonPropertyName("globalMarkHotKeyWindows")] public WindowsHotKey GlobalMarkHotKeyWindows { get; set; } = WindowsHotKey.DefaultMark;
    [JsonPropertyName("globalMarkHotKeyEnabled")] public bool GlobalMarkHotKeyEnabled { get; set; } = true;
    /// <summary>
    /// Cloud provider ids that automatic picks (first usable AI provider, automatic catch-up, ...) skip; an explicit pick
    /// or a saved key removes the id. Filled by <see cref="MigratingProviderAvailability"/>. Compared case-insensitively,
    /// as Credential Manager names keys; never changed in place (a new set each time, so a change is seen).
    /// </summary>
    [JsonPropertyName("autoExcludedProviderIDs")]
    public HashSet<string> AutoExcludedProviderIDs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// <see cref="MigratingProviderAvailability"/> ran. A fresh install (<c>new AppSettings()</c>) has nothing to migrate,
    /// so new users get automatic picks once they save a key; a file from an older build (key missing) reads as false.
    /// </summary>
    [JsonPropertyName("providerAvailabilityMigrated")] public bool ProviderAvailabilityMigrated { get; set; } = true;
    /// <summary>
    /// <see cref="MigratingAISettings"/> ran. True for a fresh install (<c>new AppSettings()</c>); a file from an older
    /// build (key missing) reads as false.
    /// </summary>
    [JsonPropertyName("aiSettingsMigrated")] public bool AISettingsMigrated { get; set; } = true;
    /// <summary>
    /// The <see cref="WhatsNew.Revision"/> last seen (the tour was finished or skipped). A fresh install
    /// (<c>new AppSettings()</c>) has nothing to see; a file from an older build (key missing) reads as 0.
    /// </summary>
    [JsonPropertyName("whatsNewSeen")] public int WhatsNewSeen { get; set; } = WhatsNew.Revision;
    /// <summary>What the live transcript shows while recording when the default transcription engine is a cloud one.</summary>
    [JsonPropertyName("cloudLiveSource")] public CloudLiveSource CloudLiveSource { get; set; } = CloudLiveSource.Off;
    /// <summary>Catalog id of the local model for <see cref="CloudLiveSource.Local"/> (display only); null = the catalog default.</summary>
    [JsonPropertyName("cloudLiveModelID")] public string? CloudLiveModelID { get; set; }
    /// <summary>With <see cref="CloudLiveSource.Realtime"/>, keep the realtime transcript as the final one instead of a cloud batch.</summary>
    [JsonPropertyName("realtimeAsFinal")] public bool RealtimeAsFinal { get; set; }
    /// <summary>Library sidebar entries per page, one of <see cref="LibraryPaging.SizeOptions"/>.</summary>
    [JsonPropertyName("libraryPageSize")] public int LibraryPageSize { get; set; } = 100;
    /// <summary>The conversation's and the recording's two panes are stacked (the transcript on top) instead of side by side.</summary>
    [JsonPropertyName("stackedPanes")] public bool StackedPanes { get; set; }
    /// <summary>Where Notes shows in the conversation's and the recording's AI panel: its own card next to the panel, or a tab.</summary>
    [JsonPropertyName("notesPosition"), JsonConverter(typeof(LenientNotesPositionConverter))]
    public NotesPosition NotesPosition { get; set; } = NotesPosition.Panel;
    /// <summary>The Notes card is shown (<see cref="NotesPosition.Panel"/> only).</summary>
    [JsonPropertyName("notesPanelShown"), JsonConverter(typeof(LenientFalseConverter))]
    public bool NotesPanelShown { get; set; }
    /// <summary>Summary/Chat's share of the split it has with the Notes card, in <see cref="NotesPanelFractionRange"/>.</summary>
    [JsonPropertyName("notesPanelFraction"), JsonConverter(typeof(NotesPanelFractionConverter))]
    public double NotesPanelFraction { get; set; } = 0.6;
    /// <summary>Screen recording frame rate, one of <see cref="ScreenFPSOptions"/>; any other value reads as 15.</summary>
    [JsonPropertyName("screenFPS"), JsonConverter(typeof(ScreenFPSConverter))] public int ScreenFPS { get; set; } = 15;
    /// <summary>Screen recording encoder quality, in <see cref="ScreenQualityRange"/>.</summary>
    [JsonPropertyName("screenQuality"), JsonConverter(typeof(ScreenQualityConverter))]
    public double ScreenQuality { get; set; } = 0.75;
    /// <summary>Draw the pointer in screen recordings.</summary>
    [JsonPropertyName("screenShowsCursor"), JsonConverter(typeof(LenientTrueConverter))]
    public bool ScreenShowsCursor { get; set; } = true;
    /// <summary>Highlight clicks in screen recordings.</summary>
    [JsonPropertyName("screenShowsClicks"), JsonConverter(typeof(LenientFalseConverter))]
    public bool ScreenShowsClicks { get; set; }
    /// <summary>Transcribe screen recordings; false = "screen only": the next screen recording gets the "no transcript" mark.</summary>
    [JsonPropertyName("screenTranscribes"), JsonConverter(typeof(LenientTrueConverter))]
    public bool ScreenTranscribes { get; set; } = true;
    /// <summary>The monitor (and area) last picked for a screen recording; null = none picked yet.</summary>
    [JsonPropertyName("screenSource"), JsonConverter(typeof(ScreenSourceConverter))]
    public RememberedScreenSource? ScreenSource { get; set; }
    /// <summary>Where the transcript shows a conversation's video.</summary>
    [JsonPropertyName("transcriptVideoLayout"), JsonConverter(typeof(LenientTranscriptVideoLayoutConverter))]
    public TranscriptVideoLayout TranscriptVideoLayout { get; set; } = TranscriptVideoLayout.Stacked;
    /// <summary>Show the camera bubble in screen recordings.</summary>
    [JsonPropertyName("screenCamera"), JsonConverter(typeof(LenientFalseConverter))] public bool ScreenCamera { get; set; }
    /// <summary>Show modifier shortcuts in a floating HUD during display/area screen recordings.</summary>
    [JsonPropertyName("screenKeyStrokes"), JsonConverter(typeof(LenientFalseConverter))]
    public bool ScreenKeyStrokes { get; set; }
    /// <summary>Show every key in the keystroke HUD, including plain typing; off by default for privacy.</summary>
    [JsonPropertyName("screenAllKeys"), JsonConverter(typeof(LenientFalseConverter))] public bool ScreenAllKeys { get; set; }
    /// <summary>"Record the screen too": Record opens the screen source chooser first.</summary>
    [JsonPropertyName("screenRecordingEnabled"), JsonConverter(typeof(LenientFalseConverter))]
    public bool ScreenRecordingEnabled { get; set; }
    /// <summary>Blur the background behind the person in the camera bubble (processed in memory, never stored).</summary>
    [JsonPropertyName("screenCameraBlur"), JsonConverter(typeof(LenientTrueConverter))]
    public bool ScreenCameraBlur { get; set; } = true;
    /// <summary>
    /// What the tray item shows while a recording runs. Stored as <c>menuBarRecordingDetail</c>, as on macOS (development
    /// builds there wrote a stale <c>menuBarRecordingInfo</c>).
    /// </summary>
    [JsonPropertyName("menuBarRecordingDetail"), JsonConverter(typeof(LenientMenuBarRecordingInfoConverter))]
    public MenuBarRecordingInfo MenuBarRecordingInfo { get; set; } = MenuBarRecordingInfo.FileSize;
    /// <summary>Offline mode: nothing leaves the machine, only loopback hosts are reached (<c>NetworkPolicy</c>).</summary>
    [JsonPropertyName("offlineMode")] public bool OfflineMode { get; set; }
    /// <summary>
    /// Custom vocabulary: names and terms used as a transcription prompt, to respell transcripts and as a spelling line in
    /// AI prompts (<c>Vocabulary</c>).
    /// </summary>
    [JsonPropertyName("vocabulary")] public List<string> Vocabulary { get; set; } = [];
    /// <summary>The MCP helper may answer tool calls (it re-reads only this key from the file on every call; off by default).</summary>
    [JsonPropertyName("mcpServerEnabled")] public bool McpServerEnabled { get; set; }
    /// <summary><c>echodiar://record/start|stop|toggle</c> may start and stop recordings (<c>echodiar://open</c> always works).</summary>
    [JsonPropertyName("urlRecordingCommandsEnabled")] public bool UrlRecordingCommandsEnabled { get; set; }

    /// <summary>Keys not modeled here, written back as read.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement> Extra { get; set; } = [];

    // Before the keys are read: a file without the key has the migration to run (Swift's decodeIfPresent ?? false).
    void IJsonOnDeserializing.OnDeserializing()
    {
        ProviderAvailabilityMigrated = false;
        AISettingsMigrated = false;
        WhatsNewSeen = 0;
    }

    /// <summary>
    /// One-time move to "key saved = available" for cloud providers (macOS <c>migratingProviderAvailability()</c>;
    /// settings only, no credential read). Every cloud provider whose effective config (the saved one, else its preset)
    /// is not enabled loses its references, which fell back to local while it was off and would otherwise switch to the
    /// cloud silently, and joins <see cref="AutoExcludedProviderIDs"/>. Unchanged (this same value) once
    /// <see cref="ProviderAvailabilityMigrated"/>.
    /// </summary>
    public AppSettings MigratingProviderAvailability()
    {
        if (ProviderAvailabilityMigrated) return this;
        var saved = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in Providers) saved.TryAdd(config.Id, config);
        var presets = ProviderConfig.Presets();
        var ids = presets.Select(p => p.Id).Concat(Providers.Select(p => p.Id)).Distinct(StringComparer.OrdinalIgnoreCase);
        var settings = this with { AutoExcludedProviderIDs = new(AutoExcludedProviderIDs, StringComparer.OrdinalIgnoreCase) };
        foreach (var id in ids)
        {
            var config = saved.GetValueOrDefault(id) ?? presets.FirstOrDefault(p => Same(p.Id, id));
            if (config is null || !config.IsCloud || config.Enabled) continue;
            // The "cleared" values are each field's default, as when the reference is invalid. "cloud:" is
            // CloudTranscription.EnginePrefix (EchoDiar.AI).
            if (Same(DefaultASRModelID, "cloud:" + id)) settings.DefaultASRModelID = null;
            if (Same(DefaultDiarizerModelID, "cloud:" + id)) settings.DefaultDiarizerModelID = null;
            if (Same(DefaultAIProviderID, id)) settings.DefaultAIProviderID = null;
            if (Same(CatchUpProviderID, id)) settings.CatchUpProviderID = "";
            if (Same(EmbeddingModelID, ModelCatalog.ApiEmbedderPrefix + id)) settings.EmbeddingModelID = DefaultEmbeddingModelID;
            settings.AutoExcludedProviderIDs.Add(id);
        }
        settings.ProviderAvailabilityMigrated = true;
        return settings;
    }

    /// <summary>
    /// One-time split of the AI settings (macOS <c>migratingAISettings()</c>): <see cref="DefaultAIProviderID"/> and
    /// <see cref="DefaultAIModel"/> fill the Summary pair and the Chat pair, each as a pair and only when both of its
    /// values are null, and an API embedder's <see cref="EmbeddingAPIModel"/> moves to its provider's
    /// <see cref="ProviderConfig.EmbeddingModel"/> (a preset without a saved config gets the preset's config first). A
    /// local embedder's leftover model is dropped. The old keys stay as read. Unchanged (this same value) once
    /// <see cref="AISettingsMigrated"/>.
    /// </summary>
    public AppSettings MigratingAISettings()
    {
        if (AISettingsMigrated) return this;
        var fillSummary = SummaryAIProviderID is null && SummaryAIModel is null;
        var fillChat = ChatAIProviderID is null && ChatAIModel is null;
        var settings = this with
        {
            SummaryAIProviderID = fillSummary ? DefaultAIProviderID : SummaryAIProviderID,
            SummaryAIModel = fillSummary ? DefaultAIModel : SummaryAIModel,
            ChatAIProviderID = fillChat ? DefaultAIProviderID : ChatAIProviderID,
            ChatAIModel = fillChat ? DefaultAIModel : ChatAIModel,
            AISettingsMigrated = true,
        };
        var model = EmbeddingAPIModel.Trim();
        if (EmbeddingModelID.StartsWith(ModelCatalog.ApiEmbedderPrefix, StringComparison.Ordinal) && model.Length > 0)
        {
            var id = EmbeddingModelID[ModelCatalog.ApiEmbedderPrefix.Length..];
            // A new list and a copy of the changed config: the list and its configs are shared with this value.
            var providers = Providers.ToList();
            if (!providers.Any(p => Same(p.Id, id)) && ProviderConfig.Presets().FirstOrDefault(p => Same(p.Id, id)) is { } preset)
                providers.Add(preset);
            settings.Providers = providers.Select(p => Same(p.Id, id) ? p with { EmbeddingModel = model } : p).ToList();
        }
        return settings;
    }

    /// <summary>
    /// The settings once the setup wizard ends (macOS <c>completingOnboarding()</c>). Only the first time marks the
    /// "What's new" tour as seen: running setup again leaves a pending tour pending.
    /// </summary>
    public AppSettings CompletingOnboarding() => this with
    {
        OnboardingCompleted = true,
        WhatsNewSeen = OnboardingCompleted ? WhatsNewSeen : WhatsNew.Revision,
    };

    /// <summary>
    /// The settings once these folders are deleted (macOS <c>clearingDefaultFolder(ifIn:)</c>):
    /// <see cref="DefaultFolderID"/> back to null when it is one of them, else unchanged (this same value). Folders and
    /// settings live in different stores, so the app calls it after a successful folder delete, with the deleted
    /// folder's id only: <see cref="Model.LibraryFolders.Delete"/> moves the subfolders up, they stay valid.
    /// </summary>
    public AppSettings ClearingDefaultFolder(IReadOnlySet<Guid> deletedIDs) =>
        DefaultFolderID is { } id && deletedIDs.Contains(id) ? this with { DefaultFolderID = null } : this;

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    void IJsonOnDeserialized.OnDeserialized()
    {
        // Read with the default comparer.
        AutoExcludedProviderIDs = new(AutoExcludedProviderIDs, StringComparer.OrdinalIgnoreCase);
        ModelIdleMinutes = Clamp(ModelIdleMinutes, ModelIdleMinutesRange);
        AutoDeleteAfterDays = Clamp(AutoDeleteAfterDays, AutoDeleteDaysRange);
        if (SpeakerCountHint is { } hint) SpeakerCountHint = Clamp(hint, SpeakerCountHintRange);
        if (!ScreenFPSOptions.Contains(ScreenFPS)) ScreenFPS = 15;
        ScreenQuality = Math.Clamp(ScreenQuality, ScreenQualityRange.Min, ScreenQualityRange.Max);
        NotesPanelFraction = Math.Clamp(NotesPanelFraction, NotesPanelFractionRange.Min, NotesPanelFractionRange.Max);
        // A shortcut the recorder refuses (a hand-edited or synced file) would take keys away from every app.
        if (!GlobalHotKeyWindows.IsAllowedGlobal) GlobalHotKeyWindows = WindowsHotKey.DefaultRecord;
        if (!GlobalPauseHotKeyWindows.IsAllowedGlobal) GlobalPauseHotKeyWindows = WindowsHotKey.DefaultPause;
        if (!GlobalMarkHotKeyWindows.IsAllowedGlobal) GlobalMarkHotKeyWindows = WindowsHotKey.DefaultMark;
        // Credential Manager names keys case-insensitively: ids differing only in case would share one API key and send
        // it to each other's host. The first wins, like Swift's uniquingKeysWith { first, _ in first }.
        Providers = Providers.DistinctBy(provider => provider.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static int Clamp(int value, (int Min, int Max) range) => Math.Clamp(value, range.Min, range.Max);
}

/// <summary>
/// A prompt the user saved, sent as a Chat tab question with one click (Swift <c>SavedPrompt</c>). Kept in
/// <see cref="AppSettings.SavedPrompts"/> as <c>{"id", "name", "prompt"}</c> (the same JSON names as macOS); ids are UUID
/// strings, so they never collide with a built-in id.
/// </summary>
public sealed record SavedPrompt
{
    [JsonPropertyName("id")] public required string Id { get; set; }
    [JsonPropertyName("name")] public required string Name { get; set; }
    [JsonPropertyName("prompt")] public required string Prompt { get; set; }
}

/// <summary>
/// The user's own system prompt for one AI feature (Swift <c>CustomPrompt</c>), kept in <see cref="CustomPrompts"/> as
/// <c>{"isOn", "text"}</c> (the same JSON names as macOS). A missing key, or a null text, reads as off / empty.
/// </summary>
public sealed record CustomPrompt
{
    /// <summary>
    /// The longest prompt sent, in UTF-8 bytes (about 1,000 tokens): more would overflow a 4,096-token model's final
    /// summary reduce.
    /// </summary>
    public const int MaxBytes = 4000;

    [JsonPropertyName("isOn")] public bool IsOn { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    /// <summary>
    /// The system message that replaces the built-in one: the trimmed text, cut to <see cref="MaxBytes"/> UTF-8 bytes on
    /// a <see cref="System.Text.Rune"/> boundary (as macOS cuts on a Unicode scalar); null (the built-in prompt) when off
    /// or blank. Computed, never written.
    /// </summary>
    [JsonIgnore]
    public string? Active
    {
        get
        {
            var trimmed = Text.Trim();
            if (!IsOn || trimmed.Length == 0) return null;
            var bytes = 0;
            var end = 0;
            foreach (var rune in trimmed.EnumerateRunes())
            {
                bytes += rune.Utf8SequenceLength;
                if (bytes > MaxBytes) break;
                end += rune.Utf16SequenceLength;
            }
            return trimmed[..end];
        }
    }
}

/// <summary>
/// The user's own system prompts, one per AI feature (Swift <c>CustomPrompts</c>), kept in
/// <see cref="AppSettings.CustomPrompts"/> as <c>{"summary", "chat", "catchUp", "liveChat", "library"}</c> (the same
/// JSON names as macOS). A missing or null feature reads as off / empty.
/// </summary>
public sealed record CustomPrompts
{
    /// <summary>Summaries: the single pass and the final reduce of a long recording.</summary>
    [JsonPropertyName("summary")] public CustomPrompt Summary { get; set; } = new();
    /// <summary>Questions in the Chat tab, and the Chat tab's chips.</summary>
    [JsonPropertyName("chat")] public CustomPrompt Chat { get; set; } = new();
    [JsonPropertyName("catchUp")] public CustomPrompt CatchUp { get; set; } = new();
    /// <summary>Questions in the Chat tab while recording.</summary>
    [JsonPropertyName("liveChat")] public CustomPrompt LiveChat { get; set; } = new();
    /// <summary>Library chat.</summary>
    [JsonPropertyName("library")] public CustomPrompt Library { get; set; } = new();
}

/// <summary>Swift <c>MeetingEndMonitor.Configuration</c>: auto-stop thresholds, clamped when read.</summary>
public sealed record MeetingEndMonitorConfiguration : IJsonOnDeserialized
{
    public static readonly (int Min, int Max) SourceInactiveRange = (20, 60);
    public static readonly (int Min, int Max) CallEndedRange = (30, 300);
    public static readonly (int Min, int Max) SilenceRange = (1, 120);
    public static readonly (int Min, int Max) MaxDurationRange = (1, 1440);

    /// <summary>Seconds the source app's input and output must both be inactive.</summary>
    [JsonPropertyName("sourceInactiveSeconds")] public int SourceInactiveSeconds { get; set; } = 25;
    /// <summary>Seconds the call-ended conditions must hold.</summary>
    [JsonPropertyName("callEndedSeconds")] public int CallEndedSeconds { get; set; } = 60;
    /// <summary>Minutes both channels must be silent.</summary>
    [JsonPropertyName("silenceMinutes")] public int SilenceMinutes { get; set; } = 10;
    /// <summary>Hard cap on the recording length, in minutes.</summary>
    [JsonPropertyName("maxDurationMinutes")] public int MaxDurationMinutes { get; set; } = 240;

    void IJsonOnDeserialized.OnDeserialized()
    {
        SourceInactiveSeconds = AppSettings.Clamp(SourceInactiveSeconds, SourceInactiveRange);
        CallEndedSeconds = AppSettings.Clamp(CallEndedSeconds, CallEndedRange);
        SilenceMinutes = AppSettings.Clamp(SilenceMinutes, SilenceRange);
        MaxDurationMinutes = AppSettings.Clamp(MaxDurationMinutes, MaxDurationRange);
    }
}

/// <summary>
/// A global shortcut for <c>RegisterHotKey</c>: a virtual-key code and a <c>MOD_*</c> mask. Both keys are required
/// when read. Stored under Windows-only keys: Carbon key codes do not map to virtual keys.
/// </summary>
public readonly record struct WindowsHotKey
{
    public const uint ModAlt = 0x1;
    public const uint ModControl = 0x2;
    public const uint ModShift = 0x4;
    public const uint ModWin = 0x8;

    /// <summary>Ctrl+Alt+R.</summary>
    public static readonly WindowsHotKey DefaultRecord = new() { VirtualKey = 0x52, Modifiers = ModControl | ModAlt };
    /// <summary>Ctrl+Alt+P.</summary>
    public static readonly WindowsHotKey DefaultPause = new() { VirtualKey = 0x50, Modifiers = ModControl | ModAlt };
    /// <summary>Ctrl+Alt+K.</summary>
    public static readonly WindowsHotKey DefaultMark = new() { VirtualKey = 0x4B, Modifiers = ModControl | ModAlt };

    /// <summary>
    /// Standard edit and window shortcuts, by English title, that a global one would take from every app (the recorder
    /// also refuses EchoDiar's own in-app shortcuts).
    /// </summary>
    public static IReadOnlyList<(WindowsHotKey Key, string Title)> StandardShortcuts { get; } =
    [
        (Ctrl('C'), "Copy"),
        (Ctrl('X'), "Cut"),
        (Ctrl('V'), "Paste"),
        (Ctrl('Z'), "Undo"),
        (Ctrl('Y'), "Redo"),
        (Ctrl('A'), "Select All"),
        (new() { VirtualKey = 0x73, Modifiers = ModAlt }, "Close"), // Alt+F4
    ];

    [JsonPropertyName("virtualKey")] public required uint VirtualKey { get; init; }
    [JsonPropertyName("modifiers")] public required uint Modifiers { get; init; }

    /// <summary>Has Ctrl or Alt: a shortcut with Shift or Win alone (or none) would take a key away from typing.</summary>
    [JsonIgnore] public bool HasCtrlOrAlt => (Modifiers & (ModControl | ModAlt)) != 0;

    /// <summary>
    /// May be read as a global shortcut: a virtual key (1...254), only <c>MOD_ALT</c>, <c>MOD_CONTROL</c>,
    /// <c>MOD_SHIFT</c> and <c>MOD_WIN</c>, Ctrl or Alt among them, and not a <see cref="StandardShortcuts"/> one.
    /// </summary>
    [JsonIgnore]
    public bool IsAllowedGlobal
    {
        get
        {
            var key = this;
            return VirtualKey is >= 1 and <= 254 && (Modifiers & ~(ModAlt | ModControl | ModShift | ModWin)) == 0
                && HasCtrlOrAlt && !StandardShortcuts.Any(s => s.Key == key);
        }
    }

    private static WindowsHotKey Ctrl(char key) => new() { VirtualKey = key, Modifiers = ModControl };
}

/// <summary>The pill's top-right corner, in points from the top-right corner of its monitor's work area (or of the meeting window).</summary>
public sealed record PillPosition
{
    [JsonPropertyName("x")] public required double X { get; set; }
    [JsonPropertyName("y")] public required double Y { get; set; }
}

/// <summary>What a detected meeting app does. An unknown value fails the read, as in Swift.</summary>
[JsonConverter(typeof(StrictCamelCaseEnumConverter<MeetingBehavior>))]
public enum MeetingBehavior
{
    /// <summary>The pill asks "Record?".</summary>
    Ask,
    /// <summary>Recording starts on its own.</summary>
    Always,
    Ignore,
}

/// <summary>What losing the recording microphone does. An unknown value fails the read, as in Swift.</summary>
[JsonConverter(typeof(StrictCamelCaseEnumConverter<RouteChangeBehavior>))]
public enum RouteChangeBehavior { Ask, Continue, Stop }

/// <summary>How playback uses the mic (left) and system (right) channels. An unknown value reads as <see cref="Mixed"/>.</summary>
[JsonConverter(typeof(PlaybackChannelsConverter))]
public enum PlaybackChannels { Mixed, Split }

public sealed class PlaybackChannelsConverter() : TolerantEnumConverter<PlaybackChannels>(PlaybackChannels.Mixed);

/// <summary>
/// Where the live transcript comes from while recording with a cloud default transcription engine. An unknown value
/// reads as <see cref="Off"/>.
/// </summary>
[JsonConverter(typeof(CloudLiveSourceConverter))]
public enum CloudLiveSource
{
    /// <summary>No live transcript.</summary>
    Off,
    /// <summary>A local model, display only; the cloud batch still writes the transcript.</summary>
    Local,
    /// <summary>The default provider's realtime WebSocket.</summary>
    Realtime,
}

public sealed class CloudLiveSourceConverter() : TolerantEnumConverter<CloudLiveSource>(CloudLiveSource.Off);

/// <summary>
/// What auto-delete moves to the trash: <see cref="AudioOnly"/> ("Audio and video", the JSON name predates video) its
/// audio and video files, <see cref="WholeConversation"/> the folder, <see cref="VideoOnly"/> its video files. Appended
/// last, as the Storage page casts its combo index to the mode; compare with <see cref="RetentionModeExtensions.Rank"/>.
/// An unknown value reads as the less destructive <see cref="AudioOnly"/>, which keeps the transcript.
/// </summary>
[JsonConverter(typeof(RetentionModeConverter))]
public enum RetentionMode { AudioOnly, WholeConversation, VideoOnly }

public static class RetentionModeExtensions
{
    /// <summary>How much the mode deletes: <see cref="RetentionMode.VideoOnly"/> &lt; <see cref="RetentionMode.AudioOnly"/> &lt; <see cref="RetentionMode.WholeConversation"/>.</summary>
    public static int Rank(this RetentionMode mode) => mode switch
    {
        RetentionMode.VideoOnly => 0,
        RetentionMode.AudioOnly => 1,
        RetentionMode.WholeConversation => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };
}

public sealed class RetentionModeConverter() : TolerantEnumConverter<RetentionMode>(RetentionMode.AudioOnly);

/// <summary>
/// How long AI summaries, catch-ups and answers are: <see cref="Concise"/> short (the default), <see cref="Full"/> as
/// before, <see cref="Brief"/> only the conclusions and action items, one line each (only summaries offer it; chat and
/// catch-up treat it as <see cref="Concise"/>). An unknown value reads as <see cref="Concise"/>.
/// </summary>
[JsonConverter(typeof(AnswerLengthConverter))]
public enum AnswerLength { Concise, Full, Brief }

public sealed class AnswerLengthConverter() : TolerantEnumConverter<AnswerLength>(AnswerLength.Concise);

/// <summary>Size of the recording pill. An unknown value reads as <see cref="Medium"/>.</summary>
[JsonConverter(typeof(PillSizeConverter))]
public enum PillSize { Small, Medium, Large }

public sealed class PillSizeConverter() : TolerantEnumConverter<PillSize>(PillSize.Medium);

/// <summary>
/// Where the transcript shows a conversation's video. An unknown value reads as <see cref="Stacked"/>, and so does the
/// former macOS <c>sideBySide</c> (the video left of the transcript).
/// </summary>
[JsonConverter(typeof(TranscriptVideoLayoutConverter))]
public enum TranscriptVideoLayout
{
    /// <summary>The video above the transcript.</summary>
    Stacked,
    /// <summary>No video.</summary>
    Hidden,
}

public sealed class TranscriptVideoLayoutConverter() : TolerantEnumConverter<TranscriptVideoLayout>(TranscriptVideoLayout.Stacked);

/// <summary>Where Notes shows in the AI panel. An unknown value reads as <see cref="Panel"/>.</summary>
[JsonConverter(typeof(NotesPositionConverter))]
public enum NotesPosition
{
    /// <summary>Its own card next to Summary/Chat, shown with a toggle.</summary>
    Panel,
    /// <summary>A tab beside Summary and Chat.</summary>
    Tab,
}

public sealed class NotesPositionConverter() : TolerantEnumConverter<NotesPosition>(NotesPosition.Panel);

/// <summary>What the tray item shows while a recording runs. An unknown value reads as <see cref="FileSize"/>.</summary>
[JsonConverter(typeof(MenuBarRecordingInfoConverter))]
public enum MenuBarRecordingInfo
{
    IconOnly,
    /// <summary>The recording's elapsed time.</summary>
    ElapsedTime,
    /// <summary>The size of the recording's files on disk so far.</summary>
    FileSize,
}

public sealed class MenuBarRecordingInfoConverter() : TolerantEnumConverter<MenuBarRecordingInfo>(MenuBarRecordingInfo.FileSize);

/// <summary>
/// The monitor (and optional area) last picked for a screen recording, under the macOS key <c>screenSource</c> with a
/// Windows shape (settings are per machine). A macOS value (<c>displayID</c>, area in points) reads as no source.
/// </summary>
public sealed record RememberedScreenSource
{
    /// <summary>The monitor's GDI device name (<c>\\.\DISPLAY1</c>).</summary>
    [JsonPropertyName("monitor")] public required string Monitor { get; set; }
    /// <summary>The recorded area; null = the whole monitor.</summary>
    [JsonPropertyName("area")] public ScreenSourceArea? Area { get; set; }
}

/// <summary>An area in monitor pixels, from the monitor's top-left corner.</summary>
public sealed record ScreenSourceArea
{
    [JsonPropertyName("x")] public required int X { get; set; }
    [JsonPropertyName("y")] public required int Y { get; set; }
    [JsonPropertyName("width")] public required int Width { get; set; }
    [JsonPropertyName("height")] public required int Height { get; set; }
}

/// <summary>
/// Swift's <c>(try? decodeIfPresent(T.self)) ?? fallback</c> for one key: null or a value of the wrong type or shape
/// reads as <paramref name="fallback"/> instead of failing the whole file. Subclass it per fallback (attributes need a
/// parameterless converter).
/// </summary>
public class LenientConverter<T>(T fallback) : JsonConverter<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var element = JsonElement.ParseValue(ref reader);
        try
        {
            return element.Deserialize<T>(options) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

public sealed class LenientTrueConverter() : LenientConverter<bool>(true);

public sealed class LenientFalseConverter() : LenientConverter<bool>(false);

public sealed class ScreenFPSConverter() : LenientConverter<int>(15);

public sealed class ScreenQualityConverter() : LenientConverter<double>(0.75);

public sealed class NotesPanelFractionConverter() : LenientConverter<double>(0.6);

public sealed class ScreenSourceConverter() : LenientConverter<RememberedScreenSource?>(null);

public sealed class LenientTranscriptVideoLayoutConverter()
    : LenientConverter<TranscriptVideoLayout>(TranscriptVideoLayout.Stacked);

public sealed class LenientMenuBarRecordingInfoConverter()
    : LenientConverter<MenuBarRecordingInfo>(MenuBarRecordingInfo.FileSize);

public sealed class LenientNotesPositionConverter() : LenientConverter<NotesPosition>(NotesPosition.Panel);

/// <summary>A synthesized Swift <c>String</c> enum: camelCase raw values; an unknown value or a number throws.</summary>
public sealed class StrictCamelCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    where T : struct, Enum;
