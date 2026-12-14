using EchoDiar.Core.Audio;
using EchoDiar.Linux.Core.Shell;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.Platform.Audio;

/// <summary>
/// Reads a browser's window title, to tell which web meeting a detected browser meeting is (Linux twin of
/// windows/src/EchoDiar.Platform/Audio/BrowserWindowTitle.cs). A Wayland client cannot list other apps' windows, so the
/// titles come from the GNOME Shell helper (<see cref="ShellHelper.ListWindowsAsync"/>); the choice of window is
/// <see cref="BrowserTitleChoice"/>: the group's root process first, its focused window, else its topmost. Without the
/// helper (not installed, disabled, not loaded yet, another desktop) there is no title, and the meeting stays a plain
/// browser meeting.
/// <para>
/// Titles are untrusted: callers only match them (<c>MeetingTitle</c>) and never log them.
/// </para>
/// </summary>
public static class BrowserWindowTitle
{
    /// <summary>The title of the group's focused window, else of its topmost window; null when the group has no titled
    /// window, the helper is unavailable, or on any failure. Runs off the calling thread.</summary>
    public static Task<string?> TitleAsync(AudioProcessGroup group) => Task.Run(async () =>
    {
        try
        {
            var windows = await ShellHelper.ListWindowsAsync().ConfigureAwait(false);
            return windows is null ? null : BrowserTitleChoice.Choose(windows, group.RootPid, group.Pids);
        }
        catch
        {
            return null;
        }
    });
}
