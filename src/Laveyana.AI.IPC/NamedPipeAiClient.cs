using System.IO.Pipes;
using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.IPC;

/// <summary>Protocol client; every operation uses its own negotiated local connection.</summary>
public sealed class NamedPipeAiClient : IAiClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMilliseconds;

    public NamedPipeAiClient(string pipeName, int connectTimeoutMilliseconds = 1500)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectTimeoutMilliseconds);
        _pipeName = pipeName;
        _connectTimeoutMilliseconds = connectTimeoutMilliseconds;
    }

    public async ValueTask ProbeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new AiException(AiErrorCode.InvalidRequest, "A provider identifier is required.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection,
            new AiIpcFrame(AiIpcFrameKind.GetModels, ProviderId: providerId), cancellationToken)
            .ConfigureAwait(false);

        var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowRemoteError(frame);
        if (frame.Kind != AiIpcFrameKind.Models || frame.Models is null ||
            frame.Models.Any(model => model is null || string.IsNullOrWhiteSpace(model.Id) ||
                string.IsNullOrWhiteSpace(model.DisplayName)) ||
            frame.Models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != frame.Models.Count)
        {
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Expected model list.");
        }

        return frame.Models;
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null)
        {
            throw new AiException(AiErrorCode.InvalidRequest, "A request is required.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection,
            new AiIpcFrame(AiIpcFrameKind.Stream, Request: request), cancellationToken)
            .ConfigureAwait(false);

        while (true)
        {
            var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            ThrowRemoteError(frame);
            if (frame.Kind != AiIpcFrameKind.Event || frame.Event is null)
            {
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Expected stream event.");
            }

            var streamEvent = frame.Event;
            if (!Enum.IsDefined(streamEvent.Kind) ||
                (streamEvent.Kind == AiStreamEventKind.TextDelta && streamEvent.Text is null) ||
                (streamEvent.Kind == AiStreamEventKind.Completed && streamEvent.Text is not null))
            {
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Unknown stream event.");
            }

            yield return streamEvent;
            if (streamEvent.Kind == AiStreamEventKind.Completed)
            {
                yield break;
            }
        }
    }

    private async ValueTask<NamedPipeClientStream> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NamedPipeClientStream(
            ".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            try
            {
                await connection.ConnectAsync(_connectTimeoutMilliseconds, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Service access denied.", exception);
            }
            catch (TimeoutException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AiIpcException(
                    AiIpcErrorCode.ConnectionUnavailable, "Could not connect to the local service.", exception);
            }
            catch (IOException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Do not mistake an ambiguous OS transport error for confirmed service absence.
                throw new AiIpcException(AiIpcErrorCode.TransportFailure, "Local service connection failed.", exception);
            }

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(_connectTimeoutMilliseconds);
            try
            {
                await WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Hello,
                    Version: AiIpcProtocol.MajorVersion), handshake.Token).ConfigureAwait(false);
                var frame = await ReadAsync(connection, handshake.Token).ConfigureAwait(false);
                ThrowRemoteError(frame);

                if (frame.Kind != AiIpcFrameKind.HelloAccepted ||
                    frame.Version != AiIpcProtocol.MajorVersion)
                {
                    throw new AiIpcException(AiIpcErrorCode.ProtocolMismatch,
                        "The local service uses an incompatible IPC protocol.");
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AiIpcException(AiIpcErrorCode.TransportFailure, "IPC handshake timed out.", exception);
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static async ValueTask<AiIpcFrame> ReadAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await AiIpcProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (IOException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiIpcException(AiIpcErrorCode.TransportFailure, "IPC connection was interrupted.", exception);
        }
    }

    private static async ValueTask WriteAsync(
        Stream stream,
        AiIpcFrame frame,
        CancellationToken cancellationToken)
    {
        try
        {
            await AiIpcProtocol.WriteAsync(stream, frame, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (IOException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiIpcException(AiIpcErrorCode.TransportFailure, "IPC connection was interrupted.", exception);
        }
    }

    private static void ThrowRemoteError(AiIpcFrame frame)
    {
        if (frame.Kind != AiIpcFrameKind.Error)
        {
            return;
        }

        var error = frame.Error;
        if (error is null || !Enum.IsDefined(error.Code))
        {
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid remote error.");
        }

        if (error.Code == AiIpcErrorCode.RemoteFailure &&
            error.ProviderCode is { } providerCode && Enum.IsDefined(providerCode))
        {
            throw new AiException(providerCode, $"Remote AI operation failed ({providerCode}).");
        }

        // Only a local connection attempt can report a connection failure. A remote
        // peer must never induce selection of the embedded fallback.
        var code = error.Code == AiIpcErrorCode.ConnectionUnavailable
            ? AiIpcErrorCode.TransportFailure
            : error.Code;
        throw new AiIpcException(code, $"Remote IPC operation failed ({code}).");
    }
}
