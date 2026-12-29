using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.IPC;

public sealed partial class NamedPipeAiClient : IAiRichClient
{
    /// <summary>A rich invocation uses an authenticated connection and is never retried or downgraded.
    /// Disposing the enumerator closes the connection and signals cooperative remote cancellation.</summary>
    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(
        AiRichRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null)
            throw new AiException(AiErrorCode.InvalidRequest, "A rich request is required.");

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.RichStream, RichRequest: request),
            cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            ThrowRemoteError(frame);
            if (frame.RichEvent is not { } item || frame != new AiIpcFrame(AiIpcFrameKind.RichEvent, RichEvent: item) ||
                !AiRichWireProtocol.IsValidEvent(item))
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid rich stream event.");
            yield return item;
            if (item.Kind == AiRichEventKind.Completed)
                yield break;
        }
    }
}
