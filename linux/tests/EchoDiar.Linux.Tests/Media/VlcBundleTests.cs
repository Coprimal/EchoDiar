using EchoDiar.Linux.Core.Media;

namespace EchoDiar.Linux.Tests.Media;

// Guards the restart that puts the bundled libVLC on LD_LIBRARY_PATH: it must happen once (never a restart loop) and
// never without a bundle.
public sealed class VlcBundleTests
{
    private const string App = "/opt/EchoDiar/";
    private const string Lib = "/opt/EchoDiar/vlc/lib";

    [Theory]
    [InlineData(true, null, Lib)]
    [InlineData(true, "/usr/local/lib", Lib + ":/usr/local/lib")]
    [InlineData(true, "/x:" + Lib, null)]
    [InlineData(false, null, null)]
    public void TheBundleGoesFirstOnTheLibraryPathOnlyWhenItIsMissingThere(bool bundled, string? current, string? expected)
    {
        var path = VlcBundle.LibraryPathToSet(App, current, file => bundled && file == Lib + "/libvlc.so");

        Assert.Equal(expected, path);
    }
}
