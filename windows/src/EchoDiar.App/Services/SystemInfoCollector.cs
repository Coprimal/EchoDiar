using System.Globalization;
using System.Runtime.InteropServices;
using EchoDiar.App.Views;
using EchoDiar.Core.Diagnostics;
using EchoDiar.Core.Settings;
#if HAS_UNO
using EchoDiar.Linux.Core.Diagnostics;
using EchoDiar.Platform.SystemServices;
#endif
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
#if HAS_UNO
            // The package and the session go into lines that the issue link also has (EnvironmentSummary picks them by key).
            Build: $"{Probe(Build, "?")} ({Probe(PackageKind, "unknown")})",
            Configuration: configuration,
            OSName: "Linux",
            OSVersion: $"{Probe(() => LinuxSystem.Distro(File.ReadAllText("/etc/os-release")), null) ?? "unknown"} ({Probe(Session, "unknown")})",
            OSBuild: Probe(() => File.ReadAllText("/proc/sys/kernel/osrelease").Trim(), "unknown"), // the kernel
#else
            Build: Probe(Build, "?"),
            Configuration: configuration,
            OSName: "Windows",
            OSVersion: Probe(() => RuntimeInformation.OSDescription, "unknown"),
            OSBuild: Probe(OSBuild, "unknown"),
#endif
            CPUArch: Name(osArch),
            ProcessArch: Name(processArch),
            // An x64 process emulated on an ARM64 PC (the line keeps macOS' "Rosetta" label).
            IsTranslated: processArch == Architecture.X64 && osArch == Architecture.Arm64,
            UniversalSlice: null,
            MemoryBytes: (ulong)Math.Max(0, Probe(() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, 0L)),
#if HAS_UNO
            // The folder itself: the path's root is / here, and the home folder is often another volume.
            FreeDiskBytes: Probe<ulong?>(() => (ulong)new DriveInfo(root).AvailableFreeSpace, null),
#else
            FreeDiskBytes: Probe<ulong?>(() => (ulong)new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace, null),
#endif
            UILanguage: Probe(() => CultureInfo.CurrentUICulture.Name, "unknown"),
            Locale: Probe(() => CultureInfo.CurrentCulture.Name, "unknown"),
#if HAS_UNO
            Settings:
            [
                $"CPU: {Probe(() => LinuxSystem.Cpu(File.ReadAllText("/proc/cpuinfo")), null) ?? "unknown"}, {Environment.ProcessorCount} threads",
                $"GPU: {Probe(Gpus, "unknown")}",
                .. Probe(() => DiagnosticReport.SettingsSummary(settings), []),
            ]);
#else
            Settings: Probe(() => DiagnosticReport.SettingsSummary(settings), []));
#endif
    }
#if HAS_UNO

    private static string PackageKind() => AppImageUpdater.RunningAppImage is not null ? "AppImage"
        : AppImageUpdater.RunsFromDeb ? ".deb" : "no package";

    private static string Session() => LinuxSystem.Session(Environment.GetEnvironmentVariable);

    /// <summary>Every graphics card's driver and PCI id, from sysfs; <c>none</c> without one.</summary>
    private static string Gpus()
    {
        var gpus = Directory.GetDirectories("/sys/class/drm")
            .Where(folder => LinuxSystem.IsCard(Path.GetFileName(folder)))
            .Order(StringComparer.Ordinal)
            .Select(folder => Probe(() => LinuxSystem.Gpu(File.ReadAllText(Path.Combine(folder, "device", "uevent"))), null) ?? "unknown")
            .ToList();
        return gpus.Count > 0 ? string.Join("; ", gpus) : "none";
    }
#endif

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
