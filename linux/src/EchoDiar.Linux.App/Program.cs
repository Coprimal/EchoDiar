using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Uno.UI.Hosting;

namespace EchoDiar.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var smoke = args.Contains("--smoke");
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new App(smoke))
            .UseX11()
            .Build();
        host.Run();
    }
}

// Hello window until the shared App sources are linked in (Phase 3).
internal sealed class App(bool smoke) : Application
{
    private Window? _window;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var text = new TextBlock
        {
            Text = "EchoDiar for Linux",
            FontSize = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _window = new Window { Title = "EchoDiar", Content = new Grid { Children = { text } } };
        if (smoke)
        {
            text.Loaded += (_, _) => _window.DispatcherQueue.TryEnqueue(ExitSmoke);
        }
        _window.Activate();
    }

    // --smoke: the main window is shown, report it and quit.
    private static void ExitSmoke()
    {
        Console.WriteLine("smoke: main window shown");
        Console.Out.Flush();
        Environment.Exit(0);
    }
}
