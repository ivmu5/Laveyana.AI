using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;

namespace Laveyana.AI.Android.Client;

public sealed partial class AndroidBinderAiClient : IAiRichClient
{
    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var start = await connection.CallAsync(new(AndroidAiCommand.StreamRich, RichRequest: request),
            cancellationToken).ConfigureAwait(false);
        if (!AndroidAiProtocol.IsValidRichReply(start, Guid.Empty, starting: true)) throw ProtocolError();
        if (start.Kind == AndroidAiReplyKind.Error) throw AndroidAiProtocol.ToException(start);
        var operation = start.OperationId;
        try
        {
            var completed = false;
            while (true)
            {
                var reply = await connection.CallAsync(new(AndroidAiCommand.Poll, operation), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!AndroidAiProtocol.IsValidRichReply(reply, operation, starting: false)) throw ProtocolError();
                switch (reply.Kind)
                {
                    case AndroidAiReplyKind.Error:
                        throw AndroidAiProtocol.ToException(reply);
                    case AndroidAiReplyKind.Pending:
                        // A terminal event and Finished are separate queue entries; a poll may race
                        // the host writing Finished, so pending is allowed until it arrives.
                        await Task.Delay(AndroidAiProtocol.PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);
                        break;
                    case AndroidAiReplyKind.RichEvent when !completed:
                        var value = reply.RichEvent!;
                        if (value.Kind == AiRichEventKind.Completed) completed = true;
                        else yield return value;
                        break;
                    case AndroidAiReplyKind.Finished when completed:
                        yield return new(AiRichEventKind.Completed);
                        yield break;
                    default:
                        throw ProtocolError();
                }
            }
        }
        finally { await CancelBestEffortAsync(connection, operation).ConfigureAwait(false); }
    }
}
