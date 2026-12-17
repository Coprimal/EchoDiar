// Linux's members of the shared Updater (windows/src/EchoDiar.App/Services/Updater.cs, whose own use App Installer and the
// Microsoft Store). Both Linux sources read one signed feed (Linux.Core's UpdateFeed, through Platform's AppImageUpdater):
// - AppImage: a check that finds a newer version also downloads it, verifies it and puts it in the place of the AppImage
//   file, in the background, so recordings go on (DownloadPercent, not IsInstalling). Only then is UpdateAvailable true:
//   "install" is a restart. The download is part of the check: the check's gate runs one at a time, and StopForOffline
//   and Dispose cancel it as they do a check. In a folder it can't write to, the update is a ManualDownload instead.
// - .deb: a newer version sets UpdateAvailable and ManualDownload: with the .deb's apt source on (AptSource), the toolbar's
//   dialog says to update with Software Updater or apt; without it, to download the new .deb. Both open the release's page.
// - None (a dev run, a publish folder): never checks.
using EchoDiar.Core.Diagnostics;
using EchoDiar.Linux.Core.Update;
using EchoDiar.Platform.SystemServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;

namespace EchoDiar.App.Services;

internal sealed partial class Updater
{
    /// <summary>The page with every download, for a feed without a usable notes page.</summary>
    private static readonly Uri LatestRelease = new("https://github.com/Coprimal/EchoDiar/releases/latest");

    /// <summary>Null when <see cref="Source"/> is None.</summary>
    private AppImageUpdater? _linux;

    private int? _downloadPercent;

    /// <summary>How far the background download is; null when none runs. It blocks nothing.</summary>
    public int? DownloadPercent
    {
        get => _downloadPercent;
        private set => SetProperty(ref _downloadPercent, value);
    }

    /// <summary>The newer version this copy can't put in its own place (UI thread only).</summary>
    private UpdateFeedOffer? _manualOffer;

    /// <summary>Whether the .deb's apt source is installed and enabled, as of the last check (UI thread only).</summary>
    private bool _aptEnabled;

    /// <summary>
    /// While <see cref="UpdateAvailable"/>: what to tell the user, and the page to open, when they have to download the
    /// update themselves (a .deb, or an AppImage in a folder EchoDiar can't write to); else null.
    /// </summary>
    public (string Text, Uri Page)? ManualDownload => _manualOffer is not { } offer
        ? null
        : (Source == UpdateSource.Deb
                ? _aptEnabled
                    ? Loc.Format("EchoDiar %@ is available. Install it with Software Updater, or run: sudo apt update && sudo apt upgrade",
                        offer.Version)
                    : Loc.Format("EchoDiar %@ is available. Download the new .deb package and install it.", offer.Version)
                : Loc.Format("EchoDiar %@ is available, but EchoDiar cannot write to the folder of its AppImage. Download the new AppImage.",
                    offer.Version),
            offer.NotesUrl ?? LatestRelease);

    /// <summary>While <see cref="UpdateAvailable"/>: it is already in the AppImage's place, so "install" is a restart, which
    /// needs no network.</summary>
    public bool IsUpdateInPlace => Source == UpdateSource.AppImage && _manualOffer is null;

    private static string AppImageGone =>
        Loc.T("EchoDiar's AppImage file was moved or deleted. Open EchoDiar again from where it is now.");

    private UpdateSource LinuxSource()
    {
        var appImage = AppImageUpdater.RunningAppImage;
        if (appImage is null && !AppImageUpdater.RunsFromDeb) return UpdateSource.None;
        var version = Package.Current.Id.Version;
        _linux = AppImageUpdater.Create(new Version(version.Major, version.Minor, version.Build), appImage);
        return appImage is null ? UpdateSource.Deb : UpdateSource.AppImage;
    }

    /// <summary>One check, off the UI thread; for an AppImage also the download. A failed request throws.</summary>
    private async Task<UpdateReport> CheckLinuxAsync(AppImageUpdater linux, CancellationToken token)
    {
        var result = await linux.CheckAsync(token);
        if (result is UpdateFeedRejected rejected)
        {
            AppLog.Error("update", $"update feed refused: {rejected.Error}");
            return await ReportAsync(UpdateReportKind.CheckFailed, () => Loc.T("The update information could not be verified."));
        }
        var offer = result as UpdateFeedOffer;
        if (offer is null) AppLog.Info("update", "update check: no update found");
        if (Source == UpdateSource.Deb)
        {
            var aptEnabled = AptSource.IsEnabled(ReadAptSources());
            Post(() =>
            {
                _manualOffer = offer ?? _manualOffer;
                _aptEnabled = aptEnabled;
                Checked(available: offer is not null, token);
            });
            return new UpdateReport(offer is null ? UpdateReportKind.UpToDate : UpdateReportKind.Available);
        }
        var inPlace = linux.InstalledVersion is not null;
        // A manual download that is offered stays so until this check knows better.
        Post(() => Checked(inPlace || offer is not null && UpdateAvailable, token));
        if (offer is not null) return await DownloadAsync(linux, offer, token);
        return new UpdateReport(inPlace ? UpdateReportKind.Available : UpdateReportKind.UpToDate);
    }

    /// <summary>The .deb's apt sources file; null when it can't be read (missing, or no permission).</summary>
    private static string? ReadAptSources()
    {
        try
        {
            return File.ReadAllText(AptSource.SourcesPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Puts the offer in the AppImage's place, or makes it a <see cref="ManualDownload"/> when the folder takes no
    /// file; else why not (a check the user asked for shows it).</summary>
    private async Task<UpdateReport> DownloadAsync(AppImageUpdater linux, UpdateFeedOffer offer, CancellationToken token)
    {
        try
        {
            var result = await linux.InstallAsync(offer, percent => Post(() => DownloadPercent = percent), token);
            if (result == AppImageInstallResult.Corrupt)
                return await ReportAsync(UpdateReportKind.InstallFailed,
                    () => Loc.Format("%@ failed its integrity check. Download it again.", $"EchoDiar {offer.Version}"));
            // An older update that is in place is restarted into first; the version it starts checks again.
            var inPlace = linux.InstalledVersion is not null;
            Post(() =>
            {
                _manualOffer = inPlace ? null : offer;
                Checked(available: true, token);
            });
            return new UpdateReport(UpdateReportKind.Available);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            AppLog.Error("update", $"update download failed: {AppLog.Describe(e)} (0x{e.HResult:X8})");
            return await ReportAsync(UpdateReportKind.InstallFailed, () => AppImageUpdater.RunningAppImage is null
                ? AppImageGone
                : Loc.Format("The download failed: %@", Reason(e)));
        }
        finally
        {
            Post(() => DownloadPercent = null);
        }
    }

    /// <summary>
    /// The AppImage's "install" (UI thread): the app quits as for "Relaunch now" and starts again from the file, which is
    /// the new version. A file that is gone is reported here, while the app still runs: once it has quit, a start that
    /// fails is only logged.
    /// </summary>
    private void RestartIntoUpdate()
    {
        if (AppImageUpdater.RunningAppImage is null)
        {
            Report = new UpdateReport(UpdateReportKind.InstallFailed, AppImageGone);
            return;
        }
        IsInstalling = true; // Nothing new starts while it quits.
        ((App)Application.Current).Relaunch();
    }

    /// <summary>A report whose text is looked up on the UI thread.</summary>
    private Task<UpdateReport> ReportAsync(UpdateReportKind kind, Func<string> reason) =>
        OnUIThreadAsync(() => Task.FromResult(new UpdateReport(kind, reason())));
}
