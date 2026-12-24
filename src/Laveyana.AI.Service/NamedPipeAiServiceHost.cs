using System.IO.Pipes;
using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;

namespace Laveyana.AI.Service;

public sealed record NamedPipeAiServiceOptions(
    string PipeName,
    int MaximumConcurrentConnections = 8,
    int HandshakeTimeoutMilliseconds = 5000,
    int OperationTimeoutMilliseconds = 600000);

/// <summary>
/// A composable per-user IPC host. Caller supplies the same runtime used for embedded operation.
/// Application-level identity and account permissions are not implemented by this MVP.
/// </summary>
public sealed class NamedPipeAiServiceHost
{
    private readonly IAiClient _runtime;
    private readonly NamedPipeAiServiceOptions _options;
    private int _running;

    public NamedPipeAiServiceHost(IAiClient runtime, NamedPipeAiServiceOptions options)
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
    }

    public async Task RunAsync(CancellationToken stoppingToken = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("The service host is already running.");
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var slots = new SemaphoreSlim(_options.MaximumConcurrentConnections);
        var connections = new List<Task>();
        var firstListener = true;

        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await slots.WaitAsync(lifetime.Token).ConfigureAwait(false);
                NamedPipeServerStream? connection = null;
                try
                {
                    var pipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
                    if (firstListener && OperatingSystem.IsWindows())
                    {
                        pipeOptions |= PipeOptions.FirstPipeInstance;
                    }

                    connection = new NamedPipeServerStream(_options.PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        pipeOptions);
                    firstListener = false;

                    await connection.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);

                    // Each handler owns its connection and concurrency slot.
                    connections.RemoveAll(task => task.IsCompletedSuccessfully);
                    connections.Add(HandleConnectionAsync(connection, slots, lifetime.Token));
                    connection = null;
                }
                catch
                {
                    connection?.Dispose();
                    slots.Release();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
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
                    await Task.WhenAll(connections).ConfigureAwait(false);
                }
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }

    private async Task HandleConnectionAsync(
        NamedPipeServerStream connection,
        SemaphoreSlim slots,
        CancellationToken stoppingToken)
    {
        try
        {
            await using var ownedConnection = connection;

            try
            {
                AiIpcFrame request;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    handshake.CancelAfter(_options.HandshakeTimeoutMilliseconds);
                    var hello = await AiIpcProtocol.ReadAsync(connection, handshake.Token).ConfigureAwait(false);
                    if (hello.Kind != AiIpcFrameKind.Hello ||
                        hello.Version != AiIpcProtocol.MajorVersion)
                    {
                        await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Error,
                            Error: new AiIpcError(AiIpcErrorCode.ProtocolMismatch)), handshake.Token)
                            .ConfigureAwait(false);
                        return;
                    }

                    await AiIpcProtocol.WriteAsync(connection,
                        new AiIpcFrame(AiIpcFrameKind.HelloAccepted, Version: AiIpcProtocol.MajorVersion),
                        handshake.Token).ConfigureAwait(false);

                    request = await AiIpcProtocol.ReadAsync(connection, handshake.Token).ConfigureAwait(false);
                }

                using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                operation.CancelAfter(_options.OperationTimeoutMilliseconds);
                var disconnectWatcher = WatchDisconnectAsync(connection, operation);

                try
                {
                    await ProcessAsync(connection, request, operation.Token).ConfigureAwait(false);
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
            }
            catch (OperationCanceledException)
            {
                // A disconnected client, a deadline or host shutdown terminates this connection.
            }
            catch (IOException)
            {
                // A probe intentionally closes the negotiated connection without a request.
            }
            catch (AiException exception)
            {
                await TrySendErrorAsync(connection,
                    new AiIpcError(AiIpcErrorCode.RemoteFailure, exception.Code), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (AiIpcException exception)
            {
                await TrySendErrorAsync(connection, new AiIpcError(exception.Code), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Never send backend exception details, credentials or message text to the IPC peer.
                await TrySendErrorAsync(connection, new AiIpcError(AiIpcErrorCode.RemoteFailure), stoppingToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            slots.Release();
        }
    }

    private async ValueTask ProcessAsync(
        Stream stream,
        AiIpcFrame request,
        CancellationToken cancellationToken)
    {
        switch (request.Kind)
        {
            case AiIpcFrameKind.GetModels when !string.IsNullOrWhiteSpace(request.ProviderId):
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

            case AiIpcFrameKind.Stream when request.Request is not null:
                await StreamResponseAsync(stream, request.Request, cancellationToken).ConfigureAwait(false);
                return;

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

    private static async ValueTask TrySendErrorAsync(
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
        }
        catch (Exception exception) when (
            exception is IOException or OperationCanceledException or ObjectDisposedException or AiIpcException)
        {
            // Error delivery is best effort; never keep a failed connection alive.
        }
    }
}
