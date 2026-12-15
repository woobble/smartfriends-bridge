using System.Text;
using SmartFriends.Api.Protocol;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class SmartFriendsMessageReaderTests
{
    [Fact]
    public async Task ReadFramesAsync_HandlesFragmentedUtf8AndMultipleMessages()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"name\":\"Grüße\"}\r\n{\"next\":true}\n");
        await using var stream = new ChunkedReadStream(bytes, 1);

        var messages = await ReadAllAsync(stream);

        Assert.Equal(["{\"name\":\"Grüße\"}", "{\"next\":true}"], messages);
    }

    [Fact]
    public async Task ReadFramesAsync_RejectsIncompleteFrameAtEndOfStream()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"partial\":true}"));

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(stream));
    }

    [Fact]
    public async Task ReadFramesAsync_RejectsOversizedFrame()
    {
        await using var stream = new MemoryStream(new byte[SmartFriendsMessageReader.MaximumFrameBytes + 1]);

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(stream));
    }

    [Fact]
    public async Task ReadFramesAsync_SkipsEmptyLinesAndInvalidUtf8Frames()
    {
        await using var validStream = new MemoryStream(Encoding.UTF8.GetBytes("\n\r\n{}\n"));
        Assert.Equal(["{}"], await ReadAllAsync(validStream));

        await using var invalidStream = new MemoryStream([0xff, (byte)'\n', (byte)'{', (byte)'}', (byte)'\n']);
        Assert.Equal(["{}"], await ReadAllAsync(invalidStream));
    }

    private static async Task<List<string>> ReadAllAsync(Stream stream)
    {
        var messages = new List<string>();
        await foreach (var message in SmartFriendsMessageReader.ReadFramesAsync(stream))
        {
            messages.Add(message);
        }

        return messages;
    }

    private sealed class ChunkedReadStream(byte[] content, int maximumChunkSize) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, maximumChunkSize)], cancellationToken);
        }
    }
}
