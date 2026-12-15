using EchoDiar.Core.Diagnostics;
using EchoDiar.Linux.Core.Diagnostics;

namespace EchoDiar.Linux.Tests.Diagnostics;

// Guards the Linux lines of the diagnostic report (a wrong or empty system in every bug report), and that the shared
// redactor, whose contract cases are macOS and Windows ones, hides Linux paths too: the exported zip goes into public issues.
public sealed class LinuxSystemTests
{
    [Fact]
    public void ReadsTheDistroAndTheHardware()
    {
        Assert.Equal("Ubuntu 26.04 LTS", LinuxSystem.Distro("NAME=\"Ubuntu\"\nPRETTY_NAME=\"Ubuntu 26.04 LTS\"\nID=ubuntu\n"));
        Assert.Equal("AMD Ryzen 7 7840U", LinuxSystem.Cpu("processor\t: 0\nmodel\t\t: 116\nmodel name\t: AMD Ryzen 7 7840U\n"));
        Assert.Equal("implementer 0x61, part 0x000",
            LinuxSystem.Cpu("processor\t: 0\nCPU implementer\t: 0x61\nCPU part\t: 0x000\n")); // arm64: no model name
        Assert.Equal("i915 8086:9A49", LinuxSystem.Gpu("DRIVER=i915\nPCI_CLASS=30000\nPCI_ID=8086:9A49\n"));
        Assert.Equal("virtio_gpu", LinuxSystem.Gpu("DRIVER=virtio_gpu\nMODALIAS=virtio:d00000010v00001AF4\n"));
    }

    [Theory]
    [InlineData("ubuntu:GNOME", "wayland", "wayland-0", "ubuntu:GNOME, wayland")]
    [InlineData("KDE", null, null, "KDE, x11")] // only DISPLAY is set
    [InlineData(null, "", "wayland-0", "unknown, wayland")]
    public void TellsTheSession(string? desktop, string? type, string? wayland, string expected) =>
        Assert.Equal(expected, LinuxSystem.Session(name => name switch
        {
            "XDG_CURRENT_DESKTOP" => desktop,
            "XDG_SESSION_TYPE" => type,
            "WAYLAND_DISPLAY" => wayland,
            _ => ":0",
        }));

    [Theory]
    [InlineData("no file /home/ada/Downloads/Secret plan.mp4: errno 2", "no file <path>.mp4: errno 2")]
    [InlineData("AppImage /tmp/.mount_EchoDiAbc/usr/bin, /run/user/1000/bus", "AppImage <path>")]
    [InlineData("read \"/home/ada/.local/share/EchoDiar/settings.json\"", "read \"<library>/settings.json\"")]
    public void RedactsLinuxPaths(string text, string expected) =>
        Assert.Equal(expected, new Redactor("/home/ada", "/home/ada/.local/share/EchoDiar").Redact(text));

    [Fact]
    public void KeepsTheSystemLinesReadable()
    {
        const string lines = "Build: 1.9.0.0 (.deb)\nOS version: Ubuntu 26.04 LTS (ubuntu:GNOME, wayland)\nOS build: 7.0.0-14-generic\n"
            + "CPU: 11th Gen Intel(R) Core(TM) i7-1185G7 @ 3.00GHz, 8 threads\nGPU: i915 8086:9A49; virtio_gpu";

        Assert.Equal(lines, new Redactor("/home/ada").Redact(lines));
    }
}
