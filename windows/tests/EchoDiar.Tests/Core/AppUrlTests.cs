using EchoDiar.Core;

namespace EchoDiar.Tests.Core;

// Guards the echodiar:// routes (security: any web page can open such a URL, so only these exact forms route and an id
// is a UUID or nothing). macOS AppURLTests uses the same URLs and expectations.
public sealed class AppUrlTests
{
    private static readonly Guid Id = Guid.Parse("6f1c2b3a-0000-4000-8000-000000000001");

    public static TheoryData<string, AppUrl> ValidUrls => new()
    {
        { "echodiar://record/start", new AppUrl.StartRecording() },
        { "echodiar://record/stop", new AppUrl.StopRecording() },
        { "echodiar://record/toggle", new AppUrl.ToggleRecording() },
        // The scheme is case-insensitive.
        { "ECHODIAR://record/start", new AppUrl.StartRecording() },
        { "echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001", new AppUrl.Open(Id) },
        { "echodiar://open?id=6F1C2B3A-0000-4000-8000-000000000001", new AppUrl.Open(Id) },
        // Windows protocol activation hands the app an empty path as "/".
        { "echodiar://open/?id=6f1c2b3a-0000-4000-8000-000000000001", new AppUrl.Open(Id) },
    };

    [Theory]
    [MemberData(nameof(ValidUrls))]
    public void ValidRoutes(string url, AppUrl expected) => Assert.Equal(expected, AppUrl.Parse(url));

    [Theory]
    [InlineData("echodiar://Record/start")]
    [InlineData("echodiar:record/start")]
    [InlineData("echodiar://record/start/x")]
    [InlineData("echodiar://record/start/")]
    [InlineData("echodiar://record")]
    [InlineData("echodiar://record/pause")]
    [InlineData("echodiar://record/start?x=1")]
    [InlineData("echodiar://open")]
    [InlineData("echodiar://open?id=../x")]
    [InlineData("echodiar://open?id=6f1c2b3a")]
    [InlineData("echodiar://record/toggle/")]
    [InlineData("echodiar://open//?id=6f1c2b3a-0000-4000-8000-000000000001")]
    [InlineData("echodiar://open/x?id=6f1c2b3a-0000-4000-8000-000000000001")]
    [InlineData("echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001&id=6f1c2b3a-0000-4000-8000-000000000002")]
    [InlineData("echodiar://open?id=6f1c2b3a-0000-4000-8000-000000000001&x=1")]
    [InlineData("https://record/start")]
    [InlineData("echodiar://")]
    public void OtherUrlsAreNull(string url) => Assert.Null(AppUrl.Parse(url));
}
