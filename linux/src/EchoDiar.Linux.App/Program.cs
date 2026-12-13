using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Uno.UI.Hosting;

namespace EchoDiar.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var smoke = args.Contains("--smoke");
        if (smoke) LogFirstChanceExceptions();
        var host = UnoPlatformHostBuilder.Create()
            .App(() => smoke ? new SmokeApp() : new App())
            .UseX11()
            .Build();
        host.Run();
    }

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
