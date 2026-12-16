using EchoDiar.Linux.Core.Update;

namespace EchoDiar.Linux.Tests.Update;

// Guards the update dialog's choice for the .deb: the app tells the apt source the package installs (the committed
// file) from one the user turned off or removed.
public sealed class AptSourceTests
{
    [Theory]
    [InlineData("committed", true)]
    [InlineData("disabled", false)]
    [InlineData("missing", false)]
    public void TheAppTellsAnEnabledAptSourceFromADisabledOrMissingOne(string source, bool enabled)
    {
        var committed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Update", "echodiar.sources"));
        var text = source switch
        {
            "committed" => committed,
            "disabled" => committed + "Enabled: no\n",
            _ => null,
        };
        Assert.Equal(enabled, AptSource.IsEnabled(text));
    }
}
