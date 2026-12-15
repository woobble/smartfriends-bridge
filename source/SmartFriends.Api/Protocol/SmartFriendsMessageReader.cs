using System.Runtime.CompilerServices;
using System.Text;

namespace SmartFriends.Api.Protocol;

internal static class SmartFriendsMessageReader
{
    internal const int MaximumFrameBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async IAsyncEnumerable<string> ReadFramesAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var buffer = new byte[4096];
        var frame = new List<byte>();

        while (true)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken);
            if (bytesRead == 0)
            {
                if (frame.Count != 0)
                {
                    throw new InvalidDataException("The SmartFriends connection ended in the middle of a message.");
                }

                yield break;
            }

            for (var index = 0; index < bytesRead; index++)
            {
                var value = buffer[index];
                if (value != (byte)'\n')
                {
                    frame.Add(value);
                    if (frame.Count > MaximumFrameBytes)
                    {
                        throw new InvalidDataException($"A SmartFriends message exceeded {MaximumFrameBytes} bytes.");
                    }

                    continue;
                }

                if (frame.Count > 0 && frame[^1] == (byte)'\r') frame.RemoveAt(frame.Count - 1);
                if (frame.Count > 0)
                {
                    string message;
                    try
                    {
                        message = StrictUtf8.GetString(frame.ToArray());
                    }
                    catch (DecoderFallbackException)
                    {
                        // The newline is a safe recovery point; discard only this malformed frame.
                        frame.Clear();
                        continue;
                    }

                    yield return message;
                }

                frame.Clear();
            }
        }
    }
}
