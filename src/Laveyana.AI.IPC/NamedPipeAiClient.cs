using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laveyana.AI.Security;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.IPC;

/// <summary>Protocol client; every operation uses its own negotiated local connection.</summary>
public sealed partial class NamedPipeAiClient : AiAttachmentWireClient, IAiClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMilliseconds;
    private readonly AiClientCredential? _credential;

    public NamedPipeAiClient(string pipeName, int connectTimeoutMilliseconds = 1500, AiClientCredential? credential = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectTimeoutMilliseconds);
        _pipeName = pipeName;
        _connectTimeoutMilliseconds = connectTimeoutMilliseconds;
        _credential = credential;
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
        if (frame.Models is null || frame != new AiIpcFrame(AiIpcFrameKind.Models, Models: frame.Models) ||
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
            if (frame.Event is null || frame != new AiIpcFrame(AiIpcFrameKind.Event, Event: frame.Event))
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
                await AuthenticateAsync(connection, handshake.Token).ConfigureAwait(false);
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

    private async ValueTask AuthenticateAsync(Stream connection, CancellationToken cancellationToken)
    {
        if (_credential is null)
        {
            // Connect first to distinguish an absent installation from an existing service
            // that cannot be used without explicitly provisioned credentials.
            throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Service credentials are required.");
        }

        var clientNonce = RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize);
        await WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Hello,
            Version: AiIpcProtocol.MajorVersion,
            ClientId: _credential.ClientId,
            ClientNonce: clientNonce), cancellationToken).ConfigureAwait(false);

        var challenge = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowHandshakeError(challenge);
        if (challenge.Kind != AiIpcFrameKind.AuthChallenge ||
            challenge.Version != AiIpcProtocol.MajorVersion)
        {
            throw new AiIpcException(AiIpcErrorCode.ProtocolMismatch,
                "The local service uses an incompatible IPC protocol.");
        }

        if (challenge.ServerNonce is not { Length: AiClientCredential.NonceSize } ||
            challenge.Proof is not { Length: AiClientCredential.ProofSize } ||
            challenge.ClientId is not null || challenge.ClientNonce is not null ||
            challenge.ProviderId is not null || challenge.Request is not null ||
            challenge.Models is not null || challenge.Event is not null || challenge.Error is not null ||
            challenge.TaskCommand is not null || challenge.TaskResult is not null ||
            challenge.AttachmentCommand is not null || challenge.AttachmentResult is not null ||
            challenge.RichRequest is not null || challenge.RichEvent is not null ||
            !_credential.VerifyServerProof(clientNonce, challenge.ServerNonce, challenge.Proof))
        {
            // Never disclose a client proof to a peer that did not prove its credential.
            throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Service authentication failed.");
        }

        await WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.AuthProof,
            Version: AiIpcProtocol.MajorVersion,
            Proof: _credential.CreateClientProof(clientNonce, challenge.ServerNonce)), cancellationToken)
            .ConfigureAwait(false);

        var accepted = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowHandshakeError(accepted);
        if (accepted.Kind != AiIpcFrameKind.HelloAccepted ||
            accepted.Version != AiIpcProtocol.MajorVersion ||
            accepted.ClientId is not null || accepted.ClientNonce is not null ||
            accepted.ServerNonce is not null || accepted.Proof is not null ||
            accepted.ProviderId is not null || accepted.Request is not null ||
            accepted.Models is not null || accepted.Event is not null || accepted.Error is not null ||
            accepted.TaskCommand is not null || accepted.TaskResult is not null ||
            accepted.AttachmentCommand is not null || accepted.AttachmentResult is not null ||
            accepted.RichRequest is not null || accepted.RichEvent is not null)
        {
            throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Service authentication failed.");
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

    private static void ThrowHandshakeError(AiIpcFrame frame)
    {
        if (frame.Kind != AiIpcFrameKind.Error)
        {
            return;
        }

        // The peer is not mutually authenticated yet. Provider-level failures and
        // locally meaningful connection-unavailable codes cannot be accepted from it.
        if (frame.RichRequest is not null || frame.RichEvent is not null)
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid handshake error.");
        var code = frame.Error?.Code switch
        {
            AiIpcErrorCode.ProtocolMismatch => AiIpcErrorCode.ProtocolMismatch,
            AiIpcErrorCode.AccessDenied => AiIpcErrorCode.AccessDenied,
            _ => AiIpcErrorCode.TransportFailure
        };
        throw new AiIpcException(code, "IPC authentication failed.");
    }

    private static void ThrowRemoteError(AiIpcFrame frame)
    {
        if (frame.Kind != AiIpcFrameKind.Error)
        {
            return;
        }

        var error = frame.Error;
        if (error is null || !Enum.IsDefined(error.Code) ||
            frame != new AiIpcFrame(AiIpcFrameKind.Error, Error: error))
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
