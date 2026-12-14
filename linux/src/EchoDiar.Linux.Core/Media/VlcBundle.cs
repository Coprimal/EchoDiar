namespace EchoDiar.Linux.Core.Media;

/// <summary>
/// The libVLC bundled next to the app (spike 1.9 layout, built by <c>linux/scripts/bundle-vlc.py</c>): <c>vlc/lib</c>
/// holds only <c>libvlc*</c> and the unversioned <c>libvlc.so</c> that Uno probes with <c>dlopen</c>; the rest is found
/// through RUNPATHs. The loader reads <c>LD_LIBRARY_PATH</c> once at process start, and LibVLCSharp takes no library
/// directory on Linux, so the app restarts itself with <c>vlc/lib</c> first on it (a launcher that already set it skips
/// the restart). Without a bundle the system's libVLC is used.
/// </summary>
public static class VlcBundle
{
    /// <summary>The bundle's library directory, relative to the app's base directory.</summary>
    public const string LibraryDirectory = "vlc/lib";

    /// <summary>
    /// The <c>LD_LIBRARY_PATH</c> to restart with: the bundle's <c>vlc/lib</c> before <paramref name="current"/>; null
    /// when there is no bundle in <paramref name="baseDirectory"/> or it is already on the path (no restart).
    /// </summary>
    public static string? LibraryPathToSet(string baseDirectory, string? current, Func<string, bool> fileExists)
    {
        var library = Path.Combine(baseDirectory, LibraryDirectory);
        if (!fileExists(Path.Combine(library, "libvlc.so"))) return null;
        var entries = (current ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Any(entry => Path.TrimEndingDirectorySeparator(entry) == library)) return null;
        return entries.Length == 0 ? library : $"{library}:{current}";
    }
}
