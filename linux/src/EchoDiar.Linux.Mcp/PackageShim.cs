// The package identity the linked Program.cs reads (Package.Current.Id.Version), under its Windows name. Internal: the
// Linux head references this assembly and has its own public Package shadow (Shims/StorageAndPackageShims.cs), so a
// second public Windows.ApplicationModel.Package would clash there (CS0433/CS0436).
namespace Windows.ApplicationModel;

/// <summary>
/// Id.Version is this assembly's version: the shared app version X.Y.Z.0 (EchoDiarVersion in linux/Directory.Build.props,
/// from the Windows package manifest), as in the head's Package shadow.
/// </summary>
internal sealed class Package
{
    private Package()
    {
    }

    public static Package Current { get; } = new();

    public PackageId Id { get; } = new();
}

internal sealed class PackageId
{
    internal PackageId()
    {
        var version = typeof(PackageId).Assembly.GetName().Version;
        Version = new PackageVersion(
            Part(version?.Major), Part(version?.Minor), Part(version?.Build), Part(version?.Revision));
    }

    public PackageVersion Version { get; }

    // An unset part of an assembly version is -1.
    private static ushort Part(int? value) => (ushort)Math.Clamp(value ?? 0, 0, ushort.MaxValue);
}

internal readonly struct PackageVersion(ushort major, ushort minor, ushort build, ushort revision)
{
    public readonly ushort Major = major;
    public readonly ushort Minor = minor;
    public readonly ushort Build = build;
    public readonly ushort Revision = revision;
}
