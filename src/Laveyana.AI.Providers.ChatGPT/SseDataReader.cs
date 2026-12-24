using System.Runtime.CompilerServices;
using System.Text;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Providers.ChatGPT;

/// <summary>
/// Bounded reader for UTF-8 SSE data frames. An incomplete frame at EOF is not dispatched.
/// </summary>
internal static class SseDataReader
{
    private const int MaxFrameCharacters = 1_048_576;

    public static async IAsyncEnumerable<string> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var buffer = new char[4096];
        var line = new StringBuilder();
        var data = new StringBuilder();
        var hasData = false;
        var skipNextLf = false;
        var isFirstCharacter = true;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await ReadChunkAsync(reader, buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0)
                yield break;

            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                if (isFirstCharacter)
                {
                    isFirstCharacter = false;
                    if (character == '\uFEFF')
                        continue;
                }

                if (skipNextLf)
                {
                    skipNextLf = false;
                    if (character == '\n')
                        continue;
                }

                if (character is not ('\r' or '\n'))
                {
                    if (line.Length == MaxFrameCharacters)
                        throw ProtocolException("The response stream exceeded the maximum SSE line size.");
                    line.Append(character);
                    continue;
                }

                skipNextLf = character == '\r';
                if (line.Length == 0)
                {
                    if (hasData)
                    {
                        var frame = data.ToString();
                        data.Clear();
                        hasData = false;
                        yield return frame;
                    }
                    continue;
                }

                if (line.Length == 4 &&
                    line[0] == 'd' && line[1] == 'a' && line[2] == 't' && line[3] == 'a')
                {
                    AppendData(string.Empty, data, ref hasData);
                }
                else if (line.Length >= 5 &&
                    line[0] == 'd' && line[1] == 'a' && line[2] == 't' && line[3] == 'a' && line[4] == ':')
                {
                    var valueStart = line.Length > 5 && line[5] == ' ' ? 6 : 5;
                    AppendData(line.ToString(valueStart, line.Length - valueStart),
                        data, ref hasData);
                }
                // Other SSE fields (including event, id, retry, and comments) do not
                // affect the JSON event data. Retry is intentionally ignored.
                line.Clear();
            }
        }
    }

    private static async ValueTask<int> ReadChunkAsync(
        StreamReader reader, char[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ProtocolException("The response stream contained invalid UTF-8 data.");
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT response stream was interrupted.");
        }
    }

    private static void AppendData(string value, StringBuilder data, ref bool hasData)
    {
        if (value.Length > MaxFrameCharacters - data.Length - (hasData ? 1 : 0))
            throw ProtocolException("The response stream exceeded the maximum SSE event size.");

        if (hasData)
            data.Append('\n');
        data.Append(value);
        hasData = true;
    }

    private static AiException ProtocolException(string message) =>
        new(AiErrorCode.ProviderProtocolViolation, message);
}
