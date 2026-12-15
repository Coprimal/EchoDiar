using System.Text;
using System.Text.RegularExpressions;
using EchoDiar.Core;
using EchoDiar.Core.Model;
using EchoDiar.Platform.SystemServices;

namespace EchoDiar.Linux.Tests.Shell;

// The PDF export has no browser behind it on Linux: a document of every kind of line the HTML export writes must come
// out as whole pages with its text in them, and a failure must leave no file that looks like an export.
public sealed class PdfDocumentWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("echodiar-pdf-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ALongConversationInSeveralScriptsFillsPages()
    {
        var path = Environment.GetEnvironmentVariable("ECHODIAR_TEST_PDF") ?? Path.Combine(_folder, "call.pdf");

        PdfDocumentWriter.Write(Html(), path);

        var pdf = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        Assert.StartsWith("%PDF-", pdf, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF", pdf.TrimEnd(), StringComparison.Ordinal);
        Assert.InRange(Regex.Count(pdf, @"/Type\s*/Page\b"), 2, 6);
        // Each font's map back to text, which copying and searching need.
        Assert.Contains("/ToUnicode", pdf, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureLeavesTheFolderAsItWas()
    {
        var path = Path.Combine(_folder, "call.pdf");

        Assert.ThrowsAny<Exception>(() => PdfDocumentWriter.Write("<html>no body</html>", path));
        Assert.ThrowsAny<Exception>(() => PdfDocumentWriter.Write(Html(), Path.Combine(_folder, "missing", "call.pdf")));

        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    private static string Html()
    {
        string[] texts =
        [
            "Chào mọi người, hôm nay chúng ta bàn về ngân sách quý bốn và những việc cần làm trước thứ Tư.",
            "我们讨论第四季度的预算，这个预算是五千美元，请大家在星期三之前完成报告。没有空格的中文也必须在行尾正确换行，标点不能出现在行首。",
            "The link is https://example.com/a/very/long/path/without/any/space/that/does/not/fit/on/one/line/of/the/page/at/all & it's <fine>.",
            "We said مرحبا بالعالم (2026) and שלום 42 in one line, then שלום 10:30, 1,000 and 3.5 (مرحبا ١٠:٣٠) went on.",
            "Emoji 👩‍💻 and a control\u0001character, decomposed tiếng Việt, ไม่มีช่องว่างระหว่างคำในภาษาไทย.",
        ];
        var segments = Enumerable.Range(0, 60)
            .Select(i => new Transcript.Segment { Speaker = i % 2 == 0 ? "me" : "S1", Start = i * 65, End = i * 65 + 60, Text = texts[i % texts.Length] })
            .ToList();
        const string summary = "# Ngân sách\n\nA paragraph of the summary.\n\n- [ ] Gửi báo cáo cho cả nhóm trước thứ Tư, kèm theo bảng ngân sách đã được cập nhật và ghi chú của cuộc họp\n- [x] 完成报告\n- A plain bullet\n\n## Next\n\nDone.";
        return ConversationExport.Html("Họp ngân sách Q4 / 预算会议", DateTimeOffset.UnixEpoch, segments, s => s == "me" ? "Me" : "Nguyễn Văn A",
            summary, null, TimeZoneInfo.Utc);
    }
}
