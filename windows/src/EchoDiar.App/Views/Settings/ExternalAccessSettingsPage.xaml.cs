using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
#if HAS_UNO
using EchoDiar.Platform.SystemServices;
#endif

namespace EchoDiar.App.Views;

/// <summary>
/// Settings › External access (macOS ExternalAccessSettingsView.swift). The toggles show <see cref="SettingsViewModel"/>
/// and change it. "Copy config for Claude Desktop" puts the MCP client config on the clipboard, kept out of the clipboard
/// history and off other devices (as Copy as prompt), and says "Copied" for 2 s.
/// </summary>
public sealed partial class ExternalAccessSettingsPage : UserControl
{
    private const string CopyGlyph = "";
    private const string CopiedGlyph = "";

    /// <summary>How long the button says "Copied" (macOS: 2 s).</summary>
    private static readonly TimeSpan CopiedDuration = TimeSpan.FromSeconds(2);

    /// <summary>The searchable rows (macOS SettingsSearch.swift, External access), each the Tag of its card.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new(
            "Allow AI apps to read your library (MCP)",
            ["MCP", "Model Context Protocol", "AI apps", "Claude Desktop", "external access", "read only", "integration", "config"]),
        new(
            "URL commands can start and stop recording",
            ["URL", "URL scheme", "echodiar://", "deep link", "link", "automation", "script", "record"]),
    ];

    private readonly SettingsViewModel _settings;
    private readonly DispatcherQueueTimer _copiedTimer;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    public ExternalAccessSettingsPage(AppViewModel model)
    {
        _settings = model.SettingsModel;
        InitializeComponent();
        PrivacyNoteText.Text = Loc.T(
            "What a connected AI app reads may be sent to that app's own AI provider. Transcripts hold other people's words: tell the people you record.");
        ClaudeDesktopCard.Description = Loc.T("Add it to Claude Desktop's config file, then restart Claude Desktop.");
        OpenUrlText.Text = "echodiar://open?id=<conversation id>";

        _copiedTimer = DispatcherQueue.CreateTimer();
        _copiedTimer.Interval = CopiedDuration;
        _copiedTimer.IsRepeating = false;
        _copiedTimer.Tick += (_, _) => ShowCopied(false);

        McpToggle.Toggled += (_, _) => Set(() => _settings.McpServerEnabled = McpToggle.IsOn);
        UrlRecordingToggle.Toggled += (_, _) => Set(() => _settings.UrlRecordingCommandsEnabled = UrlRecordingToggle.IsOn);
        CopyConfigButton.Click += (_, _) => CopyConfig();

        Loaded += (_, _) =>
        {
            _settings.PropertyChanged += OnSettingsChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _settings.PropertyChanged -= OnSettingsChanged;
            _copiedTimer.Stop();
            ShowCopied(false);
        };
    }

#if HAS_UNO
    /// <summary>The AppImage file the app runs from, or null.</summary>
    private static string? AppImage => AppImageUpdater.RunningAppImage;

    /// <summary>The .deb's link to the MCP helper.</summary>
    private const string DebHelperPath = "/usr/bin/echodiar-mcp";

    /// <summary>
    /// The MCP helper's command, the same after a restart: the AppImage file (with <c>--mcp</c>, see <see cref="Config"/>;
    /// its <c>/tmp/.mount_*</c> folder changes at every launch), else the .deb's helper, else the one next to this binary.
    /// </summary>
    private static string HelperPath =>
        AppImage is { } appImage ? appImage
        : File.Exists(DebHelperPath) ? DebHelperPath
        : Path.Combine(AppContext.BaseDirectory, "echodiar-mcp");
#else
    /// <summary>
    /// The MCP helper's command: its App Execution Alias, as an absolute path a client can start without a shell (a
    /// client does not expand <c>%LOCALAPPDATA%</c>).
    /// </summary>
    private static string HelperPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "echodiar-mcp.exe");
#endif

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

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
            McpToggle.IsOn = _settings.McpServerEnabled;
            UrlRecordingToggle.IsOn = _settings.UrlRecordingCommandsEnabled;
        }
        finally
        {
            _syncing = false;
        }
    }

#if HAS_UNO
    /// <summary>
    /// <c>{"mcpServers":{"echodiar":{"command":"&lt;helper&gt;"}}}</c>, indented; for an AppImage also
    /// <c>"args":["--mcp"]</c> after the command.
    /// </summary>
#else
    /// <summary><c>{"mcpServers":{"echodiar":{"command":"&lt;helper&gt;"}}}</c>, indented (the writer escapes the path's backslashes).</summary>
#endif
    private static string Config()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject("echodiar");
            writer.WriteString("command", HelperPath);
#if HAS_UNO
            // The client runs the command without a shell, so the AppImage's argument is an entry of its own.
            if (AppImage is not null)
            {
                writer.WriteStartArray("args");
                writer.WriteStringValue("--mcp");
                writer.WriteEndArray();
            }
#endif
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The config on the clipboard, out of its history and not roamed (as Copy as prompt); "Copied" for 2 s.</summary>
    private void CopyConfig()
    {
        var package = new DataPackage();
        package.SetText(Config());
        try
        {
            Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not copy the MCP config: {e.GetType().Name}");
            return;
        }
        ShowCopied(true);
        _copiedTimer.Stop();
        _copiedTimer.Start();
    }

    private void ShowCopied(bool copied)
    {
        CopyConfigIcon.Glyph = copied ? CopiedGlyph : CopyGlyph;
        CopyConfigText.Text = Loc.T(copied ? "Copied" : "Copy config for Claude Desktop");
    }
}
