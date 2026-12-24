using EchoDiar.Core.Audio;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// An imported file must land as a finished recording (recorder-format CAF, session and conversation files) in its
// final folder, and a failed import must leave nothing behind. A fake decoder stands in for Media Foundation, and the
// conversations root is a temporary folder.
public sealed class AudioImporterTests : IDisposable
{
    private const int SampleRate = 16_000;
    private const int Frames = 2 * SampleRate; // 2 s

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "EchoDiarTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _source;

    public AudioImporterTests()
    {
        _root = Path.Combine(_dir, "Conversations");
        _source = Path.Combine(_dir, "Sources", "Team call.wav"); // outside the root; the fake never opens it
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task ImportsStereoAsRecorderFormatCAF()
    {
        // Two distinct channels, so the average differs from either channel and from their sum.
        var left = Enumerable.Range(0, Frames).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / SampleRate))).ToArray();
        var right = Enumerable.Range(0, Frames).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * 1_000 * i / SampleRate)) + 0.1f).ToArray();

        var importer = new AudioImporter(new FakeDecoder([left, right]));

        var conversation = await importer.ImportFileAsync(_source, _root, cancellationToken: TestContext.Current.CancellationToken);

        var folder = conversation.Folder;
        Assert.Equal([folder], Directory.GetFileSystemEntries(_root)); // no .import-* left beside it
        using (var reader = new CafFile.Reader(Path.Combine(folder, "audio.caf")))
        {
            Assert.Equal(2, reader.Channels);
            Assert.Equal(SampleRate, reader.SampleRate);
            Assert.Equal(CafFile.SampleFormat.Int16, reader.Format);
            Assert.InRange(reader.Frames / reader.SampleRate, 1.95, 2.05);
            var samples = reader.Read(0, (int)reader.Frames);
            float Ch(int channel, int frame) => samples[frame * 2 + channel];
            for (var frame = 0; frame < Frames; frame++)
            {
                Assert.Equal(0f, Ch(RecordingSession.Channel.Mic, frame));
                Assert.Equal((left[frame] + right[frame]) / 2, Ch(RecordingSession.Channel.System, frame), 1e-4f);
            }
        }

        Assert.True(File.Exists(Path.Combine(folder, RecordingSession.FileName)));
        Assert.True(File.Exists(Path.Combine(folder, Conversation.FileName)));
        Assert.Equal("Team call", conversation.Title);
        Assert.Equal("Team call", RecordingSession.Read(folder).Title);
        Assert.Equal("Team call", Conversation.Read(folder).Title);
    }

    [Fact]
    public async Task UnreadableFileThrowsAndLeavesNothing()
    {
        var importer = new AudioImporter(new FailingDecoder());

        await Assert.ThrowsAsync<IOException>(
            () => importer.ImportFileAsync(_source, _root, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    private sealed class FakeDecoder(float[][] channels) : IAudioDecoder
    {
        public int ChannelCount(string path) => channels.Length;

        public double Duration(string path) => (double)channels[0].Length / SampleRate;

        public float[] DecodeToMono16k(string path, int channel, CancellationToken cancellationToken = default) => channels[channel];
    }

    private sealed class FailingDecoder : IAudioDecoder
    {
        public int ChannelCount(string path) => 2;

        public double Duration(string path) => throw new IOException("unreadable");

        public float[] DecodeToMono16k(string path, int channel, CancellationToken cancellationToken = default) => throw new IOException("unreadable");
    }
}
