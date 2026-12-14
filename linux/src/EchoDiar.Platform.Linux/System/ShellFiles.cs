using System.Diagnostics;
using EchoDiar.Core;
using EchoDiar.Platform.Interop;
using Tmds.DBus.Protocol;

// Not EchoDiar.Platform.System: that namespace would hide System for every System.-qualified name under EchoDiar.Platform.
namespace EchoDiar.Platform.SystemServices;

/// <summary>The desktop's trash (<c>gio trash</c>) and file manager (<c>org.freedesktop.FileManager1</c>).</summary>
public sealed class ShellFiles : IFileTrash
{
    private static readonly TimeSpan TrashTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Moves a file or a folder to the trash with <c>gio trash</c> (an argument list, never a shell; never
    /// <c>--force</c>, never a plain delete). Throws <see cref="FileNotFoundException"/> when nothing is there, and
    /// <see cref="IOException"/> when gio is missing, fails (e.g. a mount without a trash) or takes too long: the item
    /// then stays where it was, so the library keeps it.
    /// </summary>
    public void MoveToTrash(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            throw new FileNotFoundException("There is nothing to move to the trash.", fullPath);

        var info = new ProcessStartInfo("gio")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("trash");
        info.ArgumentList.Add("--");
        info.ArgumentList.Add(fullPath);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("gio did not start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new IOException("Could not move the item to the trash: gio is not installed.", e);
        }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TrashTimeout))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
                throw new IOException("Moving the item to the trash took too long.");
            }
            process.WaitForExit(); // Drains the redirected output.
            if (process.ExitCode != 0)
            {
                var message = error.Result.Trim();
                throw new IOException(message.Length > 0 ? message : $"gio trash failed ({process.ExitCode}).");
            }
            _ = output.Result;
        }
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException("gio trash left the item in place.");
    }

    /// <summary>
    /// Shows <paramref name="path"/> selected in the file manager (<c>FileManager1.ShowItems</c>); when that fails (no
    /// FileManager1 on the bus), opens its folder with <c>xdg-open</c>. Returns at once: the rest runs on the thread
    /// pool and only logs its failures. Throws <see cref="ArgumentException"/> for an invalid path.
    /// </summary>
    public static void Reveal(string path)
    {
        var fullPath = Path.GetFullPath(path);
        _ = Task.Run(() => RevealAsync(fullPath));
    }

    private static async Task RevealAsync(string path)
    {
        try
        {
            await DBus.CallAsync((ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader("org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                    "org.freedesktop.FileManager1", "ShowItems", "ass", MessageFlags.None);
                w.WriteArray(new[] { FileUri(path) });
                w.WriteString(""); // startup id
            }).ConfigureAwait(false);
            return;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: FileManager1.ShowItems failed, opening the folder instead: {e.Message}");
        }
        try
        {
            var info = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            info.ArgumentList.Add(Path.GetDirectoryName(path) ?? path);
            using var process = Process.Start(info);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"EchoDiar: could not open the folder of {path}: {e.Message}");
        }
    }

    /// <summary>A <c>file://</c> URI of an absolute path, each segment percent-encoded (so <c>#</c>, <c>?</c>, <c>%</c>
    /// and spaces survive).</summary>
    internal static string FileUri(string fullPath) =>
        "file://" + string.Join('/', fullPath.Split('/').Select(segment => Uri.EscapeDataString(segment)));
}
