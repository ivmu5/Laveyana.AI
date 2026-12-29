using System.Threading.Channels;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;

namespace Laveyana.AI.Android.Transport;

/// <summary>Authenticated Android calling identity. Construct only after resolving Binder.CallingUid and verifying the package signer.</summary>
public sealed record AndroidAiPrincipal(int Uid, AiServiceClientRegistration Registration);

/// <summary>Non-blocking Binder request dispatcher. Provider work executes outside Binder call threads.</summary>
public sealed class AndroidAiDispatcher : IDisposable, IAsyncDisposable
{
    private readonly IAiClient _runtime;
    private readonly AiServiceAccessControl _access;
    private readonly AiDurableTaskService? _durableTasks;
    private readonly AiAttachmentStore? _attachments;
    private readonly Func<AiServiceClientRegistration, IAiRichClient?>? _richClientFactory;
    private readonly int _maximumOperations;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _idleTimeout;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Operation> _operations = [];
    private readonly HashSet<Task> _workers = [];
    private int _stopping;
    private bool _disposed;

    public AndroidAiDispatcher(IAiClient runtime, AiServiceAccessControl access,
        int maximumOperations = 8, TimeSpan? operationTimeout = null, TimeSpan? idleTimeout = null,
        AiDurableTaskService? durableTasks = null, AiAttachmentStore? attachments = null,
        Func<AiServiceClientRegistration, IAiRichClient?>? richClientFactory = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _durableTasks = durableTasks;
        _attachments = attachments;
        _richClientFactory = richClientFactory;
        _maximumOperations = maximumOperations is > 0 and <= 128 ? maximumOperations :
            throw new ArgumentOutOfRangeException(nameof(maximumOperations));
        _operationTimeout = operationTimeout ?? TimeSpan.FromMinutes(10);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30);
        if (_operationTimeout <= TimeSpan.Zero || _operationTimeout > TimeSpan.FromHours(1) ||
            _idleTimeout <= TimeSpan.Zero || _idleTimeout > _operationTimeout)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
    }

    /// <summary>Processes one call. The optional disconnect token is only used for newly started work.</summary>
    public AndroidAiReply Dispatch(AndroidAiPrincipal principal, AndroidAiCall call,
        CancellationToken disconnect = default, IDisposable? disconnectLease = null)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(principal);
            ArgumentNullException.ThrowIfNull(call);
            if (principal.Registration is null || !ReferenceEquals(_access.FindClient(principal.Registration.Credential.ClientId), principal.Registration))
                throw new AiException(AiErrorCode.AuthorizationDenied, "Unknown Binder principal.");
            AndroidAiProtocol.Validate(call);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed || Volatile.Read(ref _stopping) != 0, this);
                switch (call.Command)
                {
                    case AndroidAiCommand.Ping:
                        return new(AndroidAiReplyKind.Ready);
                    case AndroidAiCommand.Catalog:
                    case AndroidAiCommand.Stream:
                    case AndroidAiCommand.StreamRich:
                        if (call.Command == AndroidAiCommand.StreamRich && _richClientFactory is null)
                            throw new AiException(AiErrorCode.CapabilityNotSupported, "Rich inference is not enabled.");
                        if (_operations.Count >= _maximumOperations ||
                            _operations.Values.Count(existing => ReferenceEquals(existing.Owner.Registration, principal.Registration)) >=
                            principal.Registration.MaximumOutstandingOperations)
                            throw new AiException(AiErrorCode.RateLimited, "Binder operation queue is full.");
                        var operation = new Operation(Guid.NewGuid(), principal, disconnect, _operationTimeout, _idleTimeout, disconnectLease);
                        disconnectLease = null; // The operation owns the disconnect registration until worker cleanup.
                        _operations.Add(operation.Id, operation);
                        var worker = Task.Run(() => RunAsync(operation, call));
                        _workers.Add(worker);
                        _ = worker.ContinueWith(completed =>
                        {
                            _ = completed.Exception; // Observe cleanup exceptions even without a stop waiter.
                            lock (_gate) { _workers.Remove(completed); }
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        return new(AndroidAiReplyKind.Started, operation.Id);
                    case AndroidAiCommand.Attachment:
                        if (_attachments is null)
                            throw new AiException(AiErrorCode.CapabilityNotSupported, "Attachment transfer is not enabled.");
                        var fileReply = new AndroidAiReply(AndroidAiReplyKind.Attachment,
                            AttachmentResult: AiAttachmentDispatcher.Execute(_attachments, principal.Registration, call.AttachmentCommand!));
                        _ = AndroidAiProtocol.Encode(fileReply);
                        return fileReply;
                    case AndroidAiCommand.Task:
                        if (_durableTasks is null)
                            throw new AiException(AiErrorCode.CapabilityNotSupported, "Durable tasks are not enabled.");
                        // Unlike ephemeral stream operations, a committed durable task is independent
                        // of the calling UID's process lifetime. Only authenticated ownership matters.
                        return AndroidAiProtocol.FitTaskResult(
                            AiDurableTaskDispatcher.Execute(_durableTasks, principal.Registration, call.TaskCommand!));
                    case AndroidAiCommand.Cancel:
                    case AndroidAiCommand.Poll:
                        if (!_operations.TryGetValue(call.OperationId, out var current) || !current.Owner.Equals(principal))
                            throw new AiException(AiErrorCode.AuthorizationDenied, "Unknown Binder operation.");
                        if (call.Command == AndroidAiCommand.Cancel)
                        {
                            current.Stop();
                            return new(AndroidAiReplyKind.Finished, current.Id);
                        }
                        var result = current.Poll(out var terminalRead);
                        // A channel terminal is emitted only after the provider lease has been released.
                        // Free admission synchronously when the client consumes it. Cancellation errors
                        // are not channel terminals; uncooperative workers keep their reserved slot.
                        if (terminalRead) _operations.Remove(current.Id);
                        return result;
                    default:
                        throw new AiException(AiErrorCode.InvalidRequest, "Unknown Binder command.");
                }
            }
        }
        catch (AiException exception) { return new(AndroidAiReplyKind.Error, call?.OperationId ?? default, Error: exception.Code); }
        catch (Exception) { return new(AndroidAiReplyKind.Error, call?.OperationId ?? default, Error: AiErrorCode.ProviderUnavailable); }
        finally { disconnectLease?.Dispose(); }
    }

    private async Task RunAsync(Operation operation, AndroidAiCall call)
    {
        try
        {
            if (call.Command == AndroidAiCommand.Catalog)
            {
                using var lease = await _access.AcquireCatalogAsync(operation.Owner.Registration, call.ProviderId!, operation.Token).ConfigureAwait(false);
                var models = await _runtime.GetModelsAsync(call.ProviderId!, operation.Token).ConfigureAwait(false);
                await operation.WriteAsync(new(AndroidAiReplyKind.Catalog, operation.Id, Models: models)).ConfigureAwait(false);
            }
            else if (call.Command == AndroidAiCommand.StreamRich)
            {
                // The owner-scoped rich runtime admits itself through the shared access policy.
                // Acquiring another service lease here would deadlock at a concurrency limit of one.
                var request = call.RichRequest!;
                _access.AuthorizeStream(operation.Owner.Registration, new AiRequest(request.RequestId,
                    request.ProviderId, request.ModelId, [], request.AccountId), operation.Token);
                var client = _richClientFactory!(operation.Owner.Registration) ??
                    throw new AiException(AiErrorCode.CapabilityNotSupported, "Rich inference is not enabled for this client.");
                var events = client.StreamRichAsync(request, operation.Token) ?? throw RichProtocolError();
                var completed = false;
                await foreach (var value in events.WithCancellation(operation.Token).ConfigureAwait(false))
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (completed || !AiRichWireProtocol.IsValidEvent(value)) throw RichProtocolError();
                    if (value.Kind == AiRichEventKind.Completed)
                    {
                        completed = true;
                        continue; // Confirm enumeration ends normally before exposing success.
                    }
                    if (value.Kind == AiRichEventKind.TextDelta)
                    {
                        foreach (var part in AiRichWireProtocol.SplitTextDelta(value, AndroidAiProtocol.MaximumRichTextDeltaCharacters))
                            await WriteRichEventAsync(operation, part).ConfigureAwait(false);
                    }
                    else await WriteRichEventAsync(operation, value).ConfigureAwait(false);
                }
                operation.Token.ThrowIfCancellationRequested();
                if (!completed) throw RichProtocolError();
                await WriteRichEventAsync(operation, new(AiRichEventKind.Completed)).ConfigureAwait(false);
            }
            else
            {
                using var lease = await _access.AcquireStreamAsync(operation.Owner.Registration, call.Request!, operation.Token).ConfigureAwait(false);
                await foreach (var value in _runtime.StreamAsync(call.Request!, operation.Token).WithCancellation(operation.Token).ConfigureAwait(false))
                    await operation.WriteAsync(new(AndroidAiReplyKind.Event, operation.Id, Event: value)).ConfigureAwait(false);
            }
            await operation.WriteAsync(new(AndroidAiReplyKind.Finished, operation.Id)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            try
            {
                await operation.WriteAsync(new(AndroidAiReplyKind.Error, operation.Id,
                    Error: ex is AiException ai ? ai.Code : AiErrorCode.ProviderFailure)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        }
        finally
        {
            // Keep the slot reserved while the provider runs or an unread terminal response exists.
            // A cancelled, uncooperative provider cannot be replaced with unlimited new work.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, operation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            lock (_gate)
            {
                _operations.Remove(operation.Id);
            }
            await operation.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static AiException RichProtocolError() =>
        new(AiErrorCode.ProviderProtocolViolation, "The rich inference stream violated the Binder protocol.");

    private static async ValueTask WriteRichEventAsync(Operation operation, AiRichStreamEvent value)
    {
        var reply = new AndroidAiReply(AndroidAiReplyKind.RichEvent, operation.Id, RichEvent: value);
        if (!AndroidAiProtocol.IsValidRichReply(reply, operation.Id, starting: false)) throw RichProtocolError();
        try { await operation.WriteAsync(reply).ConfigureAwait(false); }
        catch (AiException exception) when (exception.Code == AiErrorCode.InvalidRequest)
        {
            // Non-text records are atomic. Never truncate tool JSON or file metadata to fit a Parcel.
            throw RichProtocolError();
        }
    }

    /// <summary>Reject all new commands immediately, without waiting for in-flight transactions.</summary>
    public void StopAccepting() => Interlocked.Exchange(ref _stopping, 1);

    public void Dispose()
    {
        StopAccepting();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var operation in _operations.Values) operation.Stop();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        lock (_gate) return new ValueTask(Task.WhenAll(_workers));
    }

    private sealed class Operation : IAsyncDisposable
    {
        private readonly CancellationTokenSource _idle = new();
        private readonly CancellationTokenSource _lifetime;
        private readonly TimeSpan _idleTimeout;
        private readonly IDisposable? _disconnectLease;
        private Task? _stopTask;
        private readonly Channel<AndroidAiReply> _channel = Channel.CreateBounded<AndroidAiReply>(new BoundedChannelOptions(4)
        { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = false });

        public Operation(Guid id, AndroidAiPrincipal owner, CancellationToken disconnect,
            TimeSpan operationTimeout, TimeSpan idleTimeout, IDisposable? disconnectLease)
        {
            Id = id;
            Owner = owner;
            _idleTimeout = idleTimeout;
            _disconnectLease = disconnectLease;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnect, _idle.Token);
            _lifetime.CancelAfter(operationTimeout);
            _idle.CancelAfter(_idleTimeout);
        }
        public Guid Id { get; }
        public AndroidAiPrincipal Owner { get; }
        public CancellationToken Token => _lifetime.Token;
        // CancelAsync marks the token cancelled synchronously, but does not execute provider callbacks on Binder threads.
        public void Stop() => _stopTask ??= _lifetime.CancelAsync();
        public AndroidAiReply Poll(out bool terminalRead)
        {
            terminalRead = false;
            if (Token.IsCancellationRequested)
                return new(AndroidAiReplyKind.Error, Id, Error: AiErrorCode.ProviderUnavailable);
            _idle.CancelAfter(_idleTimeout);
            if (!_channel.Reader.TryRead(out var result)) return new(AndroidAiReplyKind.Pending, Id);
            terminalRead = result.Kind is AndroidAiReplyKind.Finished or AndroidAiReplyKind.Error;
            if (terminalRead) Stop();
            return result;
        }
        public ValueTask WriteAsync(AndroidAiReply reply)
        {
            // Validate serialized size before enqueue. A too-large model catalog or text delta terminates explicitly.
            _ = AndroidAiProtocol.Encode(reply);
            return _channel.Writer.WriteAsync(reply, Token);
        }
        public async ValueTask DisposeAsync()
        {
            try { if (_stopTask is not null) await _stopTask.ConfigureAwait(false); }
            catch (Exception) { /* Cancellation callback failures must not leak the operation. */ }
            finally
            {
                _idle.Dispose();
                _lifetime.Dispose();
                _disconnectLease?.Dispose();
            }
        }
    }
}
