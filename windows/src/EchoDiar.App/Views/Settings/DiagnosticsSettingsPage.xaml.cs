using EchoDiar.App.Services;
using EchoDiar.App.ViewModels;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace EchoDiar.App.Views;

/// <summary>
/// Settings › Diagnostics (macOS <c>DiagnosticsSettingsView</c>): the environment summary (<c>system-info.txt</c>) with
/// Copy, Export logs… (save dialog, then the redacted logs zipped off the UI thread and shown in File Explorer), Show logs
/// folder, and Report an issue on GitHub (the bug form with the environment prefilled). The summary is collected off the
/// UI thread each time the page is shown, so a click on the section switches at once.
/// </summary>
public sealed partial class DiagnosticsSettingsPage : UserControl
{
    /// <summary>The searchable rows (macOS SettingsSearch.swift, Diagnostics), each the Tag of its element.</summary>
    public static IReadOnlyList<SettingsEntry> SearchEntries { get; } =
    [
        new("Environment", ["diagnostics", "version", "system info", "copy", "bug", "report issue"]),
        new("Export logs…", ["diagnostics", "logs", "export logs", "crash", "crash reports", "bug", "zip"]),
        new("Show logs folder", ["diagnostics", "logs", "File Explorer"]),
        new("Report an issue on GitHub", ["diagnostics", "bug", "report issue", "crash", "GitHub"]),
    ];

    private readonly AppViewModel _model;

    /// <summary>The summary shown; null until the first collection ends (Copy and Report stay disabled until then).</summary>
    private DiagnosticReport.SystemInfo? _info;

    /// <summary>Bumped per collection: only the newest one is shown.</summary>
    private int _infoGeneration;

    /// <summary>An export (save dialog included) is running: another click does nothing.</summary>
    private bool _exporting;

    public DiagnosticsSettingsPage(AppViewModel model)
    {
        _model = model;
        InitializeComponent();
        CopyButton.Click += (_, _) => Copy();
        ExportCard.Click += (_, _) => _ = ExportAsync();
        LogsFolderCard.Click += (_, _) => _ = OpenLogsFolderAsync();
        ReportIssueCard.Click += (_, _) => ReportIssue();
        Loaded += (_, _) => _ = RefreshInfoAsync();
    }

    /// <summary>The Settings page's dialog queue (one dialog at a time); null when there is none.</summary>
    internal Func<ContentDialog, Task<bool>>? ShowDialog { get; set; }

    /// <summary>The settings may have changed since the page was last shown: the summary is collected again.</summary>
    private async Task RefreshInfoAsync()
    {
        var generation = ++_infoGeneration;
        var settings = _model.Settings;
        var (info, text) = await Task.Run(() =>
        {
            var collected = SystemInfoCollector.Collect(settings, App.Paths.Root);
            return (collected, DiagnosticReport.SystemInfoText(collected));
        });
        if (generation != _infoGeneration) return;
        _info = info;
        EnvironmentText.Text = text;
        CopyButton.IsEnabled = true;
        ReportIssueCard.IsEnabled = true;
    }

    private void Copy()
    {
        if (_info is not { } info) return;
        var package = new DataPackage();
        package.SetText(DiagnosticReport.SystemInfoText(info));
        try
        {
            Clipboard.SetContent(package);
        }
        catch (Exception e)
        {
            AppLog.Warning("app", $"could not copy the environment: {e.GetType().Name}");
        }
    }

    private void ReportIssue()
    {
        if (_info is not { } info) return;
        _ = Launcher.LaunchUriAsync(DiagnosticReport.IssueURL(DiagnosticReport.EnvironmentSummary(info)));
    }

    /// <summary>The logs folder in File Explorer, created first: it exists only once the app has logged.</summary>
    private static async Task OpenLogsFolderAsync()
    {
        try
        {
            Directory.CreateDirectory(App.Paths.Logs);
            await Launcher.LaunchFolderPathAsync(App.Paths.Logs);
        }
        catch (Exception e)
        {
            AppLog.Error("app", $"could not open the logs folder: {AppLog.Describe(e)}");
        }
    }

    // Export

    /// <summary>
    /// The save dialog (Downloads, <see cref="DiagnosticReport.FileName"/>), then off the UI thread: every stored key read
    /// once more (so the redaction knows it), the log flushed, the files staged redacted in a temp folder and zipped. The
    /// zip is then selected in File Explorer; a failure shows an alert. The destination is never logged.
    /// </summary>
    private async Task ExportAsync()
    {
        if (_exporting || XamlRoot?.ContentIslandEnvironment is not { } environment) return;
        _exporting = true;
        try
        {
            var now = DateTimeOffset.Now;
            if (await ChooseFileAsync(environment.AppWindowId, now) is not { } destination) return;
            var failed = false;
            SetBusy(true);
            try
            {
                // Reads every provider's key through RedactingSecretStore, off the UI thread: each one is registered.
                await _model.ProvidersModel.RefreshKeysAsync();
                var settings = _model.Settings;
                await Task.Run(() => Export(settings, destination, now));
                AppLog.Info("export", "logs exported");
            }
            catch (Exception e)
            {
                AppLog.Error("export", $"could not export the logs: {AppLog.Describe(e)}");
                failed = true;
            }
            finally
            {
                SetBusy(false);
            }
            if (failed) await ShowErrorAsync();
            else await RevealAsync(destination);
        }
        finally
        {
            _exporting = false;
        }
    }

    /// <summary>
    /// The chosen path, ending in <c>.zip</c>; null when cancelled or failed. The name is suggested without its
    /// extension (the dialog adds the chosen type's), as the conversation exports do.
    /// </summary>
    private static async Task<string?> ChooseFileAsync(WindowId window, DateTimeOffset now)
    {
        var picker = new FileSavePicker(window)
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(DiagnosticReport.FileName(AboutSettingsPage.Version, now)),
            SuggestedStartLocation = PickerLocationId.Downloads,
        };
        picker.FileTypeChoices.Add("ZIP", [".zip"]);
        string? path;
        try
        {
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception e)
        {
            AppLog.Error("export", $"the save dialog failed: {AppLog.Describe(e)}");
            return null;
        }
        if (string.IsNullOrEmpty(path)) return null;
        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? path : path + ".zip";
    }

    /// <summary>Stages <c>system-info.txt</c> and the redacted logs in a fresh temp folder, zips it to <paramref name="destination"/>, deletes it.</summary>
    private static void Export(AppSettings settings, string destination, DateTimeOffset now)
    {
        AppLog.Flush();
        var info = SystemInfoCollector.Collect(settings, App.Paths.Root);
        var staging = Path.Combine(Path.GetTempPath(), "EchoDiar-logs-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Windows has no .ips crash reports; app.log has each crash (crash.log, raw exception text, is not exported).
            DiagnosticReport.Stage(App.Paths.Logs, null, info, staging, now);
            try
            {
                DiagnosticReport.CreateZip(staging, destination);
            }
            catch
            {
                // A partial zip: the replaced file, if any, is already gone.
                try
                {
                    File.Delete(destination);
                }
                catch (Exception e)
                {
                    AppLog.Warning("export", $"could not delete the partial zip: {AppLog.Describe(e)}");
                }
                throw;
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch (Exception e)
            {
                AppLog.Warning("export", $"could not delete the staging folder: {AppLog.Describe(e)}");
            }
        }
    }

    /// <summary>The zip selected in File Explorer. Its own failure is only logged: the export itself worked.</summary>
    private static async Task RevealAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            await Launcher.LaunchFolderPathAsync(Path.GetDirectoryName(path)!, new FolderLauncherOptions { ItemsToSelect = { file } });
        }
        catch (Exception e)
        {
            AppLog.Warning("export", $"could not show the exported logs: {AppLog.Describe(e)}");
        }
    }

    /// <summary>The alert, without details (as macOS): the log has the error.</summary>
    private async Task ShowErrorAsync()
    {
        if (XamlRoot is not { } root || ShowDialog is not { } show) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = Loc.T("Could not export the logs."),
            CloseButtonText = Loc.T("OK"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (!await show(dialog)) AppLog.Warning("export", "another dialog is open; the export failure is not shown");
    }

    /// <summary>The export card disabled with a spinning ring while the export runs.</summary>
    private void SetBusy(bool busy)
    {
        ExportCard.IsEnabled = !busy;
        ExportProgress.IsActive = busy;
        ExportProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
