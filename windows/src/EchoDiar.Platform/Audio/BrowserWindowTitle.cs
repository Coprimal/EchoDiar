using EchoDiar.Core.Audio;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Reads a browser's window title, to tell which web meeting a detected browser meeting is (port of Swift
/// <c>BrowserWindowTitle</c>). The detected pid is usually the browser's audio utility process, which has no windows;
/// the main window belongs to the group's root process (Chrome and Edge keep it in the root), so windows of
/// <see cref="AudioProcessGroup.RootPid"/> win. Only when the root has none do windows of the group's other pids count.
/// Window titles come from the system, so no browser-specific code is needed. It is the browser's front window, not
/// necessarily the tab or window using the microphone: a match is a heuristic.
/// <para>
/// Titles are untrusted: callers only match them (<c>MeetingTitle</c>) and never log them.
/// </para>
/// </summary>
public static class BrowserWindowTitle
{
    /// <summary>Characters kept from a title.</summary>
    private const int MaxLength = 1_000;

    /// <summary>
    /// The title of the group's foreground window, else of its topmost window (Z-order); null when the group has no
    /// visible, titled window or on any failure. Runs off the calling thread. A root window wins over a foreground
    /// window of another pid in the group.
    /// </summary>
    public static Task<string?> TitleAsync(AudioProcessGroup group) => Task.Run(() =>
    {
        try
        {
            return Read(group.RootPid, group.Pids);
        }
        catch
        {
            return null;
        }
    });

    private static string? Read(int rootPid, IReadOnlyList<int> pids)
    {
        var others = new HashSet<int>(pids);
        others.Remove(rootPid);
        if (rootPid <= 0 && others.Count == 0) return null;

        List<(HWND Hwnd, string Title)> root = [], rest = [];
        PInvoke.EnumWindows((hwnd, _) =>
        {
            // The pid first: only the group's own windows are asked for their text.
            PInvoke.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid is 0 or > int.MaxValue) return true;
            var isRoot = (int)pid == rootPid;
            if (!isRoot && !others.Contains((int)pid)) return true;
            if (Eligible(hwnd) && Title(hwnd) is { } title) (isRoot ? root : rest).Add((hwnd, title));
            return true;
        }, default);

        var candidates = root.Count > 0 ? root : rest;
        if (candidates.Count == 0) return null;
        var foreground = PInvoke.GetForegroundWindow();
        var index = candidates.FindIndex(window => window.Hwnd == foreground);
        return candidates[Math.Max(index, 0)].Title;
    }

    /// <summary>Visible, not cloaked (another virtual desktop, a suspended UWP app), not a tool window. Minimized
    /// windows count: a meeting can go on in a minimized browser.</summary>
    private static unsafe bool Eligible(HWND hwnd)
    {
        if (!PInvoke.IsWindowVisible(hwnd)) return false;
        var style = (WINDOW_EX_STYLE)PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
        if (style.HasFlag(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW)) return false;
        uint cloaked = 0;
        return !PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint)).Succeeded
            || cloaked == 0;
    }

    /// <summary>At most <see cref="MaxLength"/> characters, read once into a fixed buffer (<c>GetWindowText</c>
    /// sends no message to another process's window); null when empty or unreadable.</summary>
    private static unsafe string? Title(HWND hwnd)
    {
        var buffer = stackalloc char[MaxLength + 1];
        var count = PInvoke.GetWindowText(hwnd, buffer, MaxLength + 1);
        return count > 0 ? new string(buffer, 0, Math.Min(count, MaxLength)) : null;
    }
}
