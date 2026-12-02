using System.Xml.Linq;
using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Guards what the Store's unvirtualizedResources justification promises: file write virtualization stays on everywhere
// except the one library folder (AppPaths.DefaultRoot), and registry writes stay virtualized. Also guards the names
// that the copied MCP client config and the URL scheme depend on: the echodiar-mcp.exe console alias and the echodiar
// protocol.
public sealed class PackageManifestTests
{
    private static readonly XNamespace Foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private static readonly XNamespace Uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
    private static readonly XNamespace Uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
    private static readonly XNamespace Virtualization = "http://schemas.microsoft.com/appx/manifest/virtualization/windows10";
    private static readonly XNamespace Desktop4 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/4";
    private static readonly XNamespace Desktop6 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/6";

    private static readonly XDocument Manifest =
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Package.appxmanifest"));

    [Fact]
    public void ExcludesOnlyTheLibraryFolderFromFileVirtualization()
    {
        var excluded = Assert.Single(Manifest.Descendants(Virtualization + "ExcludedDirectory"));
        Assert.Equal(@"$(KnownFolder:LocalAppData)\" + Path.GetFileName(AppPaths.DefaultRoot), excluded.Value.Trim());
    }

    [Fact]
    public void TurnsNoVirtualizationOffWholesale()
    {
        Assert.Empty(Manifest.Descendants(Desktop6 + "FileSystemWriteVirtualization"));
        Assert.Empty(Manifest.Descendants(Desktop6 + "RegistryWriteVirtualization"));
        Assert.Empty(Manifest.Descendants(Virtualization + "RegistryWriteVirtualization"));
    }

    [Fact]
    public void McpHelperIsAConsoleExecutionAliasOfTheMainApplication()
    {
        var alias = Assert.Single(Manifest.Descendants(Uap5 + "ExecutionAlias"),
            a => (string?)a.Attribute("Alias") == "echodiar-mcp.exe");
        var aliases = alias.Parent!;
        Assert.Equal("console", (string?)aliases.Attribute(Desktop4 + "Subsystem"));
        var extension = aliases.Parent!;
        Assert.Equal("windows.appExecutionAlias", (string?)extension.Attribute("Category"));
        Assert.Equal("EchoDiar.Mcp.exe", (string?)extension.Attribute("Executable"));
        Assert.Same(Application("App"), extension.Ancestors(Foundation + "Application").Single());
        // MakeAppx refuses a console alias whose Application lacks it (error 80080204). The app stays single-instance
        // through AppInstance.FindOrRegisterForKey; each MCP client runs its own helper.
        Assert.Equal("true", (string?)Application("App").Attribute(Desktop4 + "SupportsMultipleInstances"));
        Assert.Contains("desktop4", ((string?)Manifest.Root!.Attribute("IgnorableNamespaces") ?? "").Split(' '));
    }

    // MakeAppx refuses a second windows.appExecutionAlias extension in one Application (error 80080204), and one
    // extension names one exe: the App's only alias is the MCP helper's.
    [Fact]
    public void DeclaresOneExecutionAliasExtension()
    {
        var extension = Assert.Single(Manifest.Descendants(Uap5 + "Extension"),
            e => (string?)e.Attribute("Category") == "windows.appExecutionAlias");
        var alias = Assert.Single(extension.Descendants(Uap5 + "ExecutionAlias"));
        Assert.Equal("echodiar-mcp.exe", (string?)alias.Attribute("Alias"));
    }

    // The Store refuses a headless app (an Application with AppListEntry="none") without Microsoft's HeadlessAppBypass
    // waiver: the 1.8.3 Store upload failed on the former Mcp application.
    [Fact]
    public void DeclaresOnlyTheMainApplication()
    {
        var application = Assert.Single(Manifest.Descendants(Foundation + "Application"));
        Assert.Equal("App", (string?)application.Attribute("Id"));
        Assert.DoesNotContain(Manifest.Descendants(Uap + "VisualElements"), v => v.Attribute("AppListEntry") != null);
    }

    [Fact]
    public void MainApplicationHandlesTheEchodiarProtocol()
    {
        var protocol = Assert.Single(Manifest.Descendants(Uap + "Protocol"));
        Assert.Equal("echodiar", (string?)protocol.Attribute("Name"));
        Assert.Same(Application("App"), protocol.Ancestors(Foundation + "Application").Single());
    }

    private static XElement Application(string id) =>
        Assert.Single(Manifest.Descendants(Foundation + "Application"), a => (string?)a.Attribute("Id") == id);
}
