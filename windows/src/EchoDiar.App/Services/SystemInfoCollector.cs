using System.Globalization;
using System.Runtime.InteropServices;
using EchoDiar.App.Views;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
using Windows.ApplicationModel;

namespace EchoDiar.App.Services;

/// <summary>
/// Fills <see cref="DiagnosticReport.SystemInfo"/> (the launch header and <c>system-info.txt</c>) from this PC and the
/// settings (macOS <c>SystemInfoCollector</c>). Never reads the secret store: the settings summary names providers by id
/// or <c>custom (&lt;kind&gt;)</c> only. Never throws: a value it cannot read is <c>unknown</c>.
/// </summary>
internal static class SystemInfoCollector
{
    /// <param name="root">The library root (<c>AppPaths.Root</c>): its volume's free space is reported.</param>
    public static DiagnosticReport.SystemInfo Collect(AppSettings settings, string root)
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var osArch = Probe(() => RuntimeInformation.OSArchitecture, Architecture.X64);
        var processArch = Probe(() => RuntimeInformation.ProcessArchitecture, Architecture.X64);
        return new DiagnosticReport.SystemInfo(
            AppName: "EchoDiar",
            Version: Probe(() => AboutSettingsPage.Version, "?"),
            Build: Probe(Build, "?"),
            Configuration: configuration,
            OSName: "Windows",
            OSVersion: Probe(() => RuntimeInformation.OSDescription, "unknown"),
            OSBuild: Probe(OSBuild, "unknown"),
            CPUArch: Name(osArch),
            ProcessArch: Name(processArch),
            // An x64 process emulated on an ARM64 PC (the line keeps macOS' "Rosetta" label).
            IsTranslated: processArch == Architecture.X64 && osArch == Architecture.Arm64,
            UniversalSlice: null,
            MemoryBytes: (ulong)Math.Max(0, Probe(() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, 0L)),
            FreeDiskBytes: Probe<ulong?>(() => (ulong)new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace, null),
            UILanguage: Probe(() => CultureInfo.CurrentUICulture.Name, "unknown"),
            Locale: Probe(() => CultureInfo.CurrentCulture.Name, "unknown"),
            Settings: Probe(() => DiagnosticReport.SettingsSummary(settings), []));
    }

    /// <summary>The full package version (<c>1.9.0.0</c>); run without a package, the app's assembly version.</summary>
    private static string Build()
    {
        try
        {
            var v = Package.Current.Id.Version;
            return string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}");
        }
        catch (Exception)
        {
            // No package identity (an unpackaged run).
            return typeof(SystemInfoCollector).Assembly.GetName().Version?.ToString() ?? "?";
        }
    }

    /// <summary>The Windows build number (<c>26100</c>), with its revision when there is one.</summary>
    private static string OSBuild()
    {
        var v = Environment.OSVersion.Version;
        return v.Revision > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{v.Build}.{v.Revision}")
            : v.Build.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary><c>arm64</c>, <c>x64</c>, <c>x86</c>: as macOS writes them, lowercase.</summary>
    private static string Name(Architecture architecture) => architecture.ToString().ToLowerInvariant();

    private static T Probe<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
