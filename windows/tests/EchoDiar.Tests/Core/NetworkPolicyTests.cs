using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Port of macOS NetworkPolicyTests: guards the Offline mode host check. Offline, only loopback hosts pass, by exact match
// (never a suffix or prefix). Calls only the pure function, never the process-wide switch, so it is safe beside parallel
// tests.
public sealed class NetworkPolicyTests
{
    [Theory]
    // Loopback is allowed offline.
    [InlineData("http://localhost:11434/api/chat", true, true)]
    [InlineData("http://127.0.0.1:8080/v1", true, true)]
    [InlineData("http://127.5.6.7", true, true)]
    [InlineData("http://[::1]:11434/api/tags", true, true)]
    // Any other host is refused offline, look-alikes included.
    [InlineData("https://huggingface.co/api/models", true, false)]
    [InlineData("http://localhost.evil.com", true, false)]
    [InlineData("http://127.0.0.1.evil.com", true, false)]
    [InlineData("http://128.0.0.1", true, false)]
    // A leading zero reads as octal to some resolvers (0127 = 87).
    [InlineData("http://0127.0.0.1", true, false)]
    // Windows only: Uri rewrites shorthand, octal and integer forms to 127.0.0.1; they are refused like on macOS.
    [InlineData("http://127.1/", true, false)]
    [InlineData("http://0177.0.0.1/", true, false)]
    [InlineData("http://2130706433/", true, false)]
    // No host at all is refused offline.
    [InlineData("file:///tmp/model.bin", true, false)]
    // Online, everything is allowed.
    [InlineData("https://huggingface.co/api/models", false, true)]
    [InlineData("http://localhost.evil.com", false, true)]
    [InlineData("http://localhost:11434", false, true)]
    public void Allows(string uri, bool offline, bool expected) =>
        Assert.Equal(expected, NetworkPolicy.Allows(new Uri(uri), offline));

    // A relative Uri has no host: refused offline.
    [Fact]
    public void RefusesARelativeUriOffline() =>
        Assert.False(NetworkPolicy.Allows(new Uri("api/chat", UriKind.Relative), offline: true));
}
