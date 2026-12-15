using System.Collections;
using System.Runtime.InteropServices;
using EchoDiar.Linux.Core.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Uno.UI.Hosting;

namespace EchoDiar.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if DEBUG
        // Installs the GNOME Shell helper extension and exits, as Settings > General > GNOME helper does, but leaves
        // GNOME's user extensions off when they are off: exit code 0 when it was installed and enabled, 1 otherwise. Run it
        // inside the user's GNOME session.
        if (args.Contains("--install-shell-helper"))
            Environment.Exit(EchoDiar.Platform.SystemServices.ShellHelper.Install(Console.WriteLine) ? 0 : 1);
#endif
        UseBundledVlc(args);
        var smoke = args.Contains("--smoke");
        if (smoke) LogFirstChanceExceptions();
        var host = UnoPlatformHostBuilder.Create()
            .App(() => WithNotesEditorStyle(smoke ? new SmokeApp() : new App()))
            .UseX11()
            .Build();
        host.Run();
    }

    /// <summary>
    /// With the libVLC bundle next to the app (<see cref="VlcBundle"/>) and its <c>vlc/lib</c> not yet on
    /// <c>LD_LIBRARY_PATH</c>, replaces this process with itself (same pid, same arguments) with it first there: the
    /// loader reads the variable only at start, before Uno's <c>dlopen("libvlc.so")</c> and LibVLCSharp need it. A failed
    /// restart goes on without it (the system's libVLC, if any).
    /// </summary>
    private static void UseBundledVlc(string[] args)
    {
        var libraryPath = VlcBundle.LibraryPathToSet(
            AppContext.BaseDirectory, Environment.GetEnvironmentVariable("LD_LIBRARY_PATH"), File.Exists);
        // Only the app's own executable restarts as itself (not "dotnet EchoDiar.dll").
        if (libraryPath is null || Environment.ProcessPath is not { } exe || Path.GetFileName(exe) != "EchoDiar") return;
        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(e => (string)e.Key != "LD_LIBRARY_PATH")
            .Select(e => $"{e.Key}={e.Value}")
            .Append($"LD_LIBRARY_PATH={libraryPath}")
            .Append(null)
            .ToArray();
        string?[] argv = [exe, .. args, null];
        execve(exe, argv, environment);
        Console.Error.WriteLine($"EchoDiar: could not restart with the bundled libVLC (errno {Marshal.GetLastPInvokeError()})");
    }

    /// <summary>
    /// Gives the notes editor (<see cref="EchoDiar.App.Views.NotesMarkdownEditor"/>, a <c>RichEditBox</c> subclass) the
    /// RichEditBox style: Uno 7.0.65's RichEditBox sets no <c>DefaultStyleKey</c>, so a subclass finds no template and
    /// draws nothing (spike 1.6, defect 1). Drop it once the Uno pin sets the key.
    /// </summary>
    private static Application WithNotesEditorStyle(Application app)
    {
        if (app.Resources.TryGetValue("DefaultRichEditBoxStyle", out var style) && style is Style richEditBox)
            app.Resources[typeof(EchoDiar.App.Views.NotesMarkdownEditor)] =
                new Style(typeof(EchoDiar.App.Views.NotesMarkdownEditor)) { BasedOn = richEditBox };
        else
            Console.Error.WriteLine("EchoDiar: no DefaultRichEditBoxStyle: the notes editor has no template");
        return app;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int execve(string path, string?[] argv, string?[] envp);

    /// <summary>
    /// --smoke: every exception thrown, caught or not, on stderr with its first frames. A Release build has no
    /// StartupTrace or Debug output, and Uno's not-implemented members throw where the App's own catch hides them.
    /// </summary>
    private static void LogFirstChanceExceptions()
    {
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            var frames = (e.Exception.StackTrace ?? "").Split('\n').Take(3).Select(frame => frame.Trim());
            Console.Error.WriteLine($"smoke: exception {e.Exception.GetType().FullName}: {e.Exception.Message}");
            foreach (var frame in frames) Console.Error.WriteLine($"smoke:   {frame}");
        };
    }
}

public partial class App
{
    /// <summary>The main window, once OnLaunched has made it (for <see cref="SmokeApp"/>).</summary>
    private protected Window? LaunchedMainWindow => _window;
}

/// <summary>
/// --smoke (linux/scripts/buildvm.sh smoke): the real App, which quits with exit code 0 once its main window's content is
/// loaded. Polled, not Activated: the smoke runs under xvfb-run with no window manager.
/// </summary>
internal sealed class SmokeApp : App
{
    private DispatcherQueueTimer? _poll;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);
        _poll = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _poll.Interval = TimeSpan.FromMilliseconds(100);
        _poll.Tick += (_, _) =>
        {
            if (LaunchedMainWindow?.Content is not FrameworkElement { IsLoaded: true }) return;
            _poll.Stop();
            Console.WriteLine("smoke: main window shown");
            Console.Out.Flush();
            Environment.Exit(0);
        };
        _poll.Start();
    }
}
