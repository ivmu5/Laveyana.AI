using System.IO.Pipes;
using System.Security.Cryptography;
using Laveyana.AI.Security;
using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;

namespace Laveyana.AI.Service;

public sealed record NamedPipeAiServiceOptions(
    string PipeName,
    int MaximumConcurrentConnections = 8,
    int HandshakeTimeoutMilliseconds = 5000,
    int OperationTimeoutMilliseconds = 600000);

/// <summary>
/// A composable per-user IPC host. Caller supplies the same runtime used for embedded operation.
/// Every connection must authenticate using a provisioned application credential.
/// Requests are authorized and admitted before the runtime is invoked.
/// </summary>
public sealed class NamedPipeAiServiceHost
{
    private readonly IAiClient _runtime;
    private readonly NamedPipeAiServiceOptions _options;
    private readonly AiServiceAccessControl? _accessControl;
    private readonly AiDurableTaskService? _tasks;
    private readonly AiAttachmentStore? _attachments;
    private readonly Func<AiServiceClientRegistration, IAiRichClient?>? _richClientFactory;
    private int _running;

    public NamedPipeAiServiceHost(IAiClient runtime, NamedPipeAiServiceOptions options,
        AiServiceAccessControl? accessControl = null, AiDurableTaskService? tasks = null, AiAttachmentStore? attachments = null,
        Func<AiServiceClientRegistration, IAiRichClient?>? richClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.PipeName);
        if (options.MaximumConcurrentConnections is < 1 or > 254)
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaximumConcurrentConnections));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.HandshakeTimeoutMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.OperationTimeoutMilliseconds);
        _runtime = runtime;
        _options = options;
        _accessControl = accessControl;
        _tasks = tasks;
        _attachments = attachments;
        _richClientFactory = richClientFactory;
    }

    public async Task RunAsync(CancellationToken stoppingToken = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("The service host is already running.");
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var listeners = new List<NamedPipeServerStream>(_options.MaximumConcurrentConnections);
        Task[] workers = [];

        try
        {
            // Keep the entire listener pool alive for the lifetime of the host. On Unix,
            // the last disposed server instance also closes its shared listening socket,
            // resetting any clients already queued on that socket.
            for (var index = 0; index < _options.MaximumConcurrentConnections; index++)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var pipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
                if (index == 0 && OperatingSystem.IsWindows())
                {
                    pipeOptions |= PipeOptions.FirstPipeInstance;
                }

                listeners.Add(new NamedPipeServerStream(_options.PipeName, PipeDirection.InOut,
                    _options.MaximumConcurrentConnections, PipeTransmissionMode.Byte, pipeOptions));
            }

            workers = listeners.Select(listener => RunListenerAsync(listener, lifetime.Token)).ToArray();

            // Workers are persistent. If one unexpectedly stops, shut down all others
            // and surface any worker fault rather than waiting indefinitely for the pool.
            await Task.WhenAny(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal cancellation during startup.
        }
        finally
        {
            try
            {
                try
                {
                    await lifetime.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
            }
            finally
            {
                try
                {
                    foreach (var listener in listeners)
                    {
                        listener.Dispose();
                    }
                }
                finally
                {
                    Volatile.Write(ref _running, 0);
                }
            }
        }
    }

    private async Task RunListenerAsync(
        NamedPipeServerStream listener,
        CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await listener.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
                {
                    // The Unix current-user check may reject a peer after accepting
                    // its socket. .NET closes that peer and retains the listener.
                    continue;
                }

                try
                {
                    var terminalResponseSent = await HandleConnectionAsync(listener, stoppingToken)
                        .ConfigureAwait(false);
                    if (terminalResponseSent)
                    {
                        // DisconnectNamedPipe can discard unread data. Give a well-behaved
                        // client time to consume the response and close before recycling this
                        // listener. A peer holding the connection open is still bounded.
                        await WaitForPeerCloseAsync(listener, stoppingToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Disconnect only the accepted connection, never the listening instance.
                    listener.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown while accepting or processing a connection.
        }
    }

    private async Task<bool> HandleConnectionAsync(
        NamedPipeServerStream connection,
        CancellationToken stoppingToken)
    {
        try
        {
            AiIpcFrame request;
            AiServiceClientRegistration client;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                handshake.CancelAfter(_options.HandshakeTimeoutMilliseconds);
                client = await AuthenticateAsync(connection, handshake.Token).ConfigureAwait(false);
                request = await AiIpcProtocol.ReadAsync(connection, handshake.Token).ConfigureAwait(false);
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            operation.CancelAfter(_options.OperationTimeoutMilliseconds);
            var disconnectWatcher = WatchDisconnectAsync(connection, operation);

            try
            {
                await ProcessAsync(connection, client, request, operation.Token).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await operation.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    await disconnectWatcher.ConfigureAwait(false);
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            // A disconnected client, a deadline or host shutdown terminates this connection.
            return false;
        }
        catch (IOException)
        {
            // A probe intentionally closes the negotiated connection without a request.
            return false;
        }
        catch (AiException exception)
        {
            return await TrySendErrorAsync(connection,
                new AiIpcError(AiIpcErrorCode.RemoteFailure, exception.Code), stoppingToken)
                .ConfigureAwait(false);
        }
        catch (AiIpcException exception)
        {
            return await TrySendErrorAsync(connection, new AiIpcError(exception.Code), stoppingToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never send backend exception details, credentials or message text to the IPC peer.
            return await TrySendErrorAsync(connection, new AiIpcError(AiIpcErrorCode.RemoteFailure), stoppingToken)
                .ConfigureAwait(false);
        }
    }

    private async ValueTask<AiServiceClientRegistration> AuthenticateAsync(
        Stream connection,
        CancellationToken cancellationToken)
    {
        var hello = await AiIpcProtocol.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        if (hello.Kind == AiIpcFrameKind.Hello && hello.Version != AiIpcProtocol.MajorVersion)
        {
            throw new AiIpcException(AiIpcErrorCode.ProtocolMismatch, "Incompatible IPC version.");
        }

        var client = _accessControl?.FindClient(hello.ClientId);
        if (hello.Kind != AiIpcFrameKind.Hello || hello.Version != AiIpcProtocol.MajorVersion ||
            client is null || hello.ClientNonce is not { Length: AiClientCredential.NonceSize } ||
            hello.ServerNonce is not null || hello.Proof is not null ||
            hello.ProviderId is not null || hello.Request is not null ||
            hello.Models is not null || hello.Event is not null || hello.Error is not null ||
            hello.TaskCommand is not null || hello.TaskResult is not null ||
            hello.AttachmentCommand is not null || hello.AttachmentResult is not null ||
            hello.RichRequest is not null || hello.RichEvent is not null)
        {
            throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Client authentication failed.");
        }

        var serverNonce = RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize);
        await AiIpcProtocol.WriteAsync(connection,
            new AiIpcFrame(AiIpcFrameKind.AuthChallenge,
                Version: AiIpcProtocol.MajorVersion,
                ServerNonce: serverNonce,
                Proof: client.Credential.CreateServerProof(hello.ClientNonce, serverNonce)),
            cancellationToken).ConfigureAwait(false);

        var proof = await AiIpcProtocol.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        if (proof.Kind != AiIpcFrameKind.AuthProof || proof.Version != AiIpcProtocol.MajorVersion ||
            proof.Proof is not { Length: AiClientCredential.ProofSize } ||
            proof.ClientId is not null || proof.ClientNonce is not null || proof.ServerNonce is not null ||
            proof.ProviderId is not null || proof.Request is not null ||
            proof.Models is not null || proof.Event is not null || proof.Error is not null ||
            proof.TaskCommand is not null || proof.TaskResult is not null ||
            proof.AttachmentCommand is not null || proof.AttachmentResult is not null ||
            proof.RichRequest is not null || proof.RichEvent is not null ||
            !client.Credential.VerifyClientProof(hello.ClientNonce, serverNonce, proof.Proof))
        {
            throw new AiIpcException(AiIpcErrorCode.AccessDenied, "Client authentication failed.");
        }

        await AiIpcProtocol.WriteAsync(connection,
            new AiIpcFrame(AiIpcFrameKind.HelloAccepted, Version: AiIpcProtocol.MajorVersion),
            cancellationToken).ConfigureAwait(false);
        return client;
    }

    private async ValueTask WaitForPeerCloseAsync(
        Stream connection,
        CancellationToken stoppingToken)
    {
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        grace.CancelAfter(_options.HandshakeTimeoutMilliseconds);
        try
        {
            // A zero-byte read is peer EOF; any additional byte violates the one-request protocol.
            var buffer = new byte[1];
            await connection.ReadAsync(buffer.AsMemory(), grace.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // The peer disconnected, or the bounded close grace expired.
        }
    }

    private async ValueTask ProcessAsync(
        Stream stream,
        AiServiceClientRegistration client,
        AiIpcFrame request,
        CancellationToken cancellationToken)
    {
        if (request.Version != 0 || request.ClientId is not null ||
            request.ClientNonce is not null || request.ServerNonce is not null || request.Proof is not null ||
            request.Models is not null || request.Event is not null || request.Error is not null || request.TaskResult is not null ||
            (request.Kind != AiIpcFrameKind.TaskCommand && request.TaskCommand is not null) ||
            request.AttachmentResult is not null ||
            (request.Kind != AiIpcFrameKind.AttachmentCommand && request.AttachmentCommand is not null) ||
            request.RichEvent is not null ||
            (request.Kind != AiIpcFrameKind.RichStream && request.RichRequest is not null))
        {
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid IPC operation envelope.");
        }

        // The principal comes only from the completed mutual authentication. A request
        // cannot change the client or attach independent credentials.
        switch (request.Kind)
        {
            case AiIpcFrameKind.GetModels when !string.IsNullOrWhiteSpace(request.ProviderId) && request.Request is null:
            {
                using var admission = await _accessControl!.AcquireCatalogAsync(client, request.ProviderId, cancellationToken)
                    .ConfigureAwait(false);
                var models = await _runtime.GetModelsAsync(request.ProviderId, cancellationToken)
                    .ConfigureAwait(false);
                if (models is null ||
                    models.Any(model => model is null || string.IsNullOrWhiteSpace(model.Id) ||
                        string.IsNullOrWhiteSpace(model.DisplayName)) ||
                    models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != models.Count)
                {
                    throw new AiIpcException(AiIpcErrorCode.RemoteFailure, "Invalid runtime model catalog.");
                }

                await AiIpcProtocol.WriteAsync(stream,
                    new AiIpcFrame(AiIpcFrameKind.Models, Models: models), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            case AiIpcFrameKind.Stream when request.Request is not null && request.ProviderId is null:
            {
                using var admission = await _accessControl!.AcquireStreamAsync(client, request.Request, cancellationToken)
                    .ConfigureAwait(false);
                await StreamResponseAsync(stream, request.Request, cancellationToken).ConfigureAwait(false);
                return;
            }

            case AiIpcFrameKind.RichStream when request.ProviderId is null && request.Request is null &&
                request.RichRequest is { } richRequest:
            {
                if (_richClientFactory is null)
                    throw new AiException(AiErrorCode.CapabilityNotSupported, "Rich streaming is not enabled.");
                if (richRequest.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(richRequest.ModelId) ||
                    richRequest.Messages is not { Count: > 0 and <= 128 })
                    throw new AiException(AiErrorCode.InvalidRequest, "A valid rich request is required.");
                // The factory receives only the mutually authenticated principal. Apply the existing
                // provider/account grants before creating a caller-scoped runtime. The rich runtime
                // itself owns the admission lease, attachment checks, and tool policy.
                _accessControl!.AuthorizeStream(client, new AiRequest(richRequest.RequestId,
                    richRequest.ProviderId, richRequest.ModelId, [], richRequest.AccountId), cancellationToken);
                var richClient = _richClientFactory(client) ??
                    throw new AiException(AiErrorCode.CapabilityNotSupported, "Rich streaming is not enabled.");
                await StreamRichResponseAsync(stream, richClient, richRequest, cancellationToken).ConfigureAwait(false);
                return;
            }

            case AiIpcFrameKind.TaskCommand when request.ProviderId is null && request.Request is null &&
                request.TaskCommand is { } command:
            {
                if (_tasks is null)
                    throw new AiException(AiErrorCode.CapabilityNotSupported, "Durable tasks are not enabled.");
                cancellationToken.ThrowIfCancellationRequested();
                var result = DurableTaskDispatcher.Execute(_tasks, client, command);
                await AiIpcProtocol.WriteAsync(stream,
                    new AiIpcFrame(AiIpcFrameKind.TaskResult, TaskResult: result), cancellationToken).ConfigureAwait(false);
                return;
            }

            case AiIpcFrameKind.AttachmentCommand when request.ProviderId is null && request.Request is null &&
                request.AttachmentCommand is { } fileCommand:
            {
                if (_attachments is null)
                    throw new AiException(AiErrorCode.CapabilityNotSupported, "Attachment transfer is not enabled.");
                var result = AiAttachmentDispatcher.Execute(_attachments, client, fileCommand, cancellationToken);
                await AiIpcProtocol.WriteAsync(stream,
                    new AiIpcFrame(AiIpcFrameKind.AttachmentResult, AttachmentResult: result), cancellationToken).ConfigureAwait(false);
                return;
            }

            default:
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid IPC request.");
        }
    }

    private async ValueTask StreamResponseAsync(
        Stream stream,
        AiRequest request,
        CancellationToken cancellationToken)
    {
        AiStreamEvent? completed = null;
        await foreach (var streamEvent in _runtime.StreamAsync(request, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (completed is not null || streamEvent is null || !Enum.IsDefined(streamEvent.Kind) ||
                (streamEvent.Kind == AiStreamEventKind.TextDelta && streamEvent.Text is null) ||
                (streamEvent.Kind == AiStreamEventKind.Completed && streamEvent.Text is not null))
            {
                throw new AiIpcException(AiIpcErrorCode.RemoteFailure, "Invalid runtime stream sequence.");
            }

            // Defer the successful terminal event until the stream ends without an error.
            if (streamEvent.Kind == AiStreamEventKind.Completed)
            {
                completed = streamEvent;
                continue;
            }

            await AiIpcProtocol.WriteAsync(stream,
                new AiIpcFrame(AiIpcFrameKind.Event, Event: streamEvent), cancellationToken)
                .ConfigureAwait(false);
        }

        if (completed is null)
        {
            throw new AiIpcException(AiIpcErrorCode.RemoteFailure, "Runtime stream ended without completion.");
        }

        await AiIpcProtocol.WriteAsync(stream,
            new AiIpcFrame(AiIpcFrameKind.Event, Event: completed), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask StreamRichResponseAsync(
        Stream stream, IAiRichClient client, AiRichRequest request, CancellationToken cancellationToken)
    {
        var completed = false;
        var events = client.StreamRichAsync(request, cancellationToken) ??
            throw new AiException(AiErrorCode.ProviderProtocolViolation, "Missing rich stream.");
        await foreach (var item in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed || item is null || !AiRichWireProtocol.IsValidEvent(item))
                throw new AiException(AiErrorCode.ProviderProtocolViolation, "Invalid rich stream event.");
            if (item.Kind == AiRichEventKind.Completed)
            {
                // Commit terminal success only after enumeration ends normally.
                completed = true;
                continue;
            }

            await AiIpcProtocol.WriteAsync(stream, new AiIpcFrame(AiIpcFrameKind.RichEvent, RichEvent: item),
                cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!completed)
            throw new AiException(AiErrorCode.ProviderProtocolViolation, "Rich stream ended without completion.");
        await AiIpcProtocol.WriteAsync(stream, new AiIpcFrame(AiIpcFrameKind.RichEvent,
            RichEvent: new AiRichStreamEvent(AiRichEventKind.Completed)), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WatchDisconnectAsync(Stream connection, CancellationTokenSource operation)
    {
        try
        {
            // The one-request protocol does not accept additional bytes after dispatch.
            var buffer = new byte[1];
            await connection.ReadAsync(buffer.AsMemory(), operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            // A broken pipe is also a disconnect.
        }

        if (!operation.IsCancellationRequested)
        {
            await operation.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask<bool> TrySendErrorAsync(
        Stream connection,
        AiIpcError error,
        CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(1000);
        try
        {
            await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Error, Error: error),
                timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or OperationCanceledException or ObjectDisposedException or AiIpcException)
        {
            // Error delivery is best effort; never keep a failed connection alive.
            return false;
        }
    }
}
