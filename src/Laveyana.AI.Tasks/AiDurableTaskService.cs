using Laveyana.AI.Abstractions;
using Laveyana.AI.Security;

namespace Laveyana.AI.Tasks;

/// <summary>Service-side durable work coordinator. Callers must supply the principal established by
/// the authenticated transport, never an identity deserialized from a client request.</summary>
/// <remarks>Each accepted task is persisted before returning; a single non-preemptive worker
/// selects by priority then submission order. Only queued tasks may resume execution on restart.</remarks>
public sealed class AiDurableTaskService : IAsyncDisposable
{
    private readonly IAiClient _runtime;
    private readonly AiServiceAccessControl _access;
    private readonly AiTaskOptions _options;
    private readonly LocalTaskStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionRecord> _sessions = new();
    private readonly Dictionary<Guid, OperationRecord> _tasks = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private long _sequence;
    private Guid _activeId;
    private CancellationTokenSource? _active;
    private Task? _activeCancelTask;
    private bool _stopping;
    private Task? _disposeTask;
    private Exception? _fault;

    public AiDurableTaskService(IAiClient runtime, AiServiceAccessControl access,
        string storeDirectory, AiTaskOptions? options = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _options = options ?? new AiTaskOptions();
        _options.Validate();
        _store = new LocalTaskStore(storeDirectory);
        try { Recover(); }
        catch
        {
            _store.Dispose();
            _shutdown.Dispose();
            _wake.Dispose();
            throw;
        }
        _worker = Task.Run(WorkerLoopAsync);
    }

    public AiTaskSession CreateSession(AiServiceClientRegistration owner, string providerId,
        string modelId, string? accountId = null)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var binding = VerifyPrincipal(owner);
            ValidateScope(providerId, modelId, accountId);
            var session = new AiTaskSession(Guid.NewGuid(), providerId, modelId, accountId, DateTimeOffset.UtcNow);
            AuthorizeSession(owner, session);
            if (_sessions.Count >= _options.MaximumSessions || _sessions.Values.Count(sessionRecord =>
                    IsOwner(sessionRecord.OwnerClientId, sessionRecord.OwnerBinding, owner, binding)) >=
                    _options.MaximumSessionsPerOwner)
                throw Limit("The retained session limit was reached.");
            var record = new SessionRecord(owner.Credential.ClientId, binding, session);
            Persist(() => _store.AddSession(record));
            _sessions.Add(session.Id, record);
            return session;
        }
    }

    public AiTaskSession GetSession(AiServiceClientRegistration owner, Guid sessionId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            return FindSession(owner, sessionId).Session;
        }
    }

    public IReadOnlyList<AiTaskSession> ListSessions(AiServiceClientRegistration owner)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var binding = VerifyPrincipal(owner);
            return _sessions.Values.Where(record => IsOwner(record.OwnerClientId, record.OwnerBinding, owner, binding)
                    && CanAccess(() => AuthorizeSession(owner, record.Session)))
                .Select(record => record.Session)
                .OrderBy(session => session.CreatedAt).ThenBy(session => session.Id).ToArray();
        }
    }

    /// <summary>Persists an independent invocation. Full message context is supplied explicitly by
    /// the caller. A service-owned session identifier is never passed to the provider.</summary>
    public AiTaskSnapshot Submit(AiServiceClientRegistration owner, Guid sessionId,
        IReadOnlyList<AiMessage> messages, AiTaskPriority priority = AiTaskPriority.Normal,
        AiCapabilities requiredCapabilities = AiCapabilities.None)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var sessionRecord = FindSession(owner, sessionId);
            if (!Enum.IsDefined(priority))
                throw Invalid("Unknown task priority.");
            var snapshotMessages = ValidateMessages(messages, requiredCapabilities);
            var owned = _tasks.Values.Where(task => IsOwner(task.OwnerClientId, task.OwnerBinding,
                owner, sessionRecord.OwnerBinding));
            if (_tasks.Count >= _options.MaximumTasks || owned.Count() >= _options.MaximumTasksPerOwner ||
                _tasks.Values.Count(record => !record.Task.IsTerminal) >= _options.MaximumOutstandingTasks ||
                owned.Count(record => !record.Task.IsTerminal) >= Math.Min(
                    _options.MaximumOutstandingTasksPerOwner, owner.MaximumOutstandingOperations))
                throw Limit("The durable task retention or outstanding operation limit was reached.");

            var session = sessionRecord.Session;
            var now = DateTimeOffset.UtcNow;
            var task = new AiTaskSnapshot(Guid.NewGuid(), session.Id, priority, AiTaskStatus.Queued, now, now);
            var request = new AiRequest(Guid.NewGuid(), session.ProviderId, session.ModelId,
                snapshotMessages, session.AccountId, SessionId: null, RequiredCapabilities: requiredCapabilities);
            var record = new OperationRecord(sessionRecord.OwnerClientId, sessionRecord.OwnerBinding, task,
                checked(_sequence + 1), request, []);
            Persist(() => _store.AddOperation(record));
            _tasks.Add(task.Id, record);
            _sequence = record.Sequence;
            WakeWorker();
            return task;
        }
    }

    public AiTaskSnapshot GetTask(AiServiceClientRegistration owner, Guid taskId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            return FindTask(owner, taskId).Task;
        }
    }

    public IReadOnlyList<AiTaskSnapshot> ListTasks(AiServiceClientRegistration owner, Guid sessionId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            _ = FindSession(owner, sessionId);
            return _tasks.Values.Where(record => record.Task.SessionId == sessionId)
                .OrderBy(record => record.Sequence).Select(record => record.Task).ToArray();
        }
    }

    public AiTaskEventPage ReadEvents(AiServiceClientRegistration owner, Guid taskId, int afterSequence = 0,
        int limit = 128)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var record = FindTask(owner, taskId);
            if (afterSequence < 0 || afterSequence > record.Events.Length || limit is < 1 or > 256)
                throw Invalid("The event cursor or page limit is invalid.");
            var events = record.Events.Skip(afterSequence).Take(limit).ToArray();
            var nextCursor = afterSequence + events.Length;
            return new AiTaskEventPage(record.Task, events, nextCursor, nextCursor < record.Events.Length);
        }
    }

    public AiTaskSnapshot Cancel(AiServiceClientRegistration owner, Guid taskId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var record = FindTask(owner, taskId);
            var status = record.Task.Status;
            if (status is AiTaskStatus.Queued or AiTaskStatus.Running)
            {
                record = ChangeStatus(record, status == AiTaskStatus.Queued ?
                    AiTaskStatus.Cancelled : AiTaskStatus.CancellationRequested);
                if (status == AiTaskStatus.Running && _activeId == taskId && _active is not null)
                    _activeCancelTask ??= _active.CancelAsync();
            }
            // CancelAsync marks the token cancelled synchronously without executing foreign
            // provider callbacks on Binder or named-pipe request threads.
            return record.Task;
        }
    }

    public void DeleteTask(AiServiceClientRegistration owner, Guid taskId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            var record = FindTask(owner, taskId);
            if (!record.Task.IsTerminal)
                throw Invalid("Only terminal tasks can be removed.");
            Persist(() => _store.DeleteOperation(taskId));
            _tasks.Remove(taskId);
        }
    }

    public void DeleteSession(AiServiceClientRegistration owner, Guid sessionId)
    {
        lock (_gate)
        {
            EnsureAvailable();
            _ = FindSession(owner, sessionId);
            if (_tasks.Values.Any(record => record.Task.SessionId == sessionId))
                throw Invalid("Remove retained tasks before deleting their session.");
            Persist(() => _store.DeleteSession(sessionId));
            _sessions.Remove(sessionId);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_active is not null) _activeCancelTask ??= _active.CancelAsync();
            _disposeTask ??= Task.Run(StopAsync);
            return new ValueTask(_disposeTask);
        }
    }

    private async Task StopAsync()
    {
        try
        {
            try { await _shutdown.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
            await _worker.ConfigureAwait(false);
        }
        finally
        {
            _store.Dispose();
            _shutdown.Dispose();
            _wake.Dispose();
        }
    }

    private async Task WorkerLoopAsync()
    {
        try
        {
            while (true)
            {
                OperationRecord? record;
                AiServiceClientRegistration? owner;
                CancellationTokenSource? cancellation;
                lock (_gate)
                {
                    if (_stopping || _fault is not null)
                        return;
                    record = _tasks.Values.Where(candidate => candidate.Task.Status == AiTaskStatus.Queued)
                        .OrderByDescending(candidate => candidate.Task.Priority)
                        .ThenBy(candidate => candidate.Sequence).FirstOrDefault();
                    if (record is null)
                    {
                        owner = null;
                        cancellation = null;
                    }
                    else
                    {
                        owner = _access.FindClient(record.OwnerClientId);
                        if (owner is null || !IsOwner(record.OwnerClientId, record.OwnerBinding, owner,
                                owner.Credential.GetOwnershipBinding()) ||
                            !CanAccess(() => _access.AuthorizeStream(owner!, record.Request)))
                        {
                            ChangeStatus(record, AiTaskStatus.Failed, AiErrorCode.AuthorizationDenied);
                            continue;
                        }
                        // Mark Running durably before any potential provider invocation. An uncertain
                        // outcome can never be silently replayed after a crash.
                        record = ChangeStatus(record, AiTaskStatus.Running);
                        cancellation = new CancellationTokenSource();
                        _activeId = record.Task.Id;
                        _active = cancellation;
                    }
                }
                if (record is null)
                {
                    await _wake.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                    continue;
                }

                try { await ExecuteAsync(record, owner!, cancellation!).ConfigureAwait(false); }
                finally
                {
                    Task? cancellationCompletion;
                    lock (_gate)
                    {
                        _activeId = Guid.Empty;
                        _active = null;
                        cancellationCompletion = _activeCancelTask;
                        _activeCancelTask = null;
                    }
                    try
                    {
                        if (cancellationCompletion is not null)
                            await cancellationCompletion.ConfigureAwait(false);
                    }
                    catch (Exception) { /* Provider cancellation callbacks cannot leak the operation. */ }
                    finally { cancellation!.Dispose(); }
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            lock (_gate) { _fault ??= exception; }
        }
    }

    private async Task ExecuteAsync(OperationRecord record, AiServiceClientRegistration owner,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        AiErrorCode? error = null;
        var completed = false;
        try
        {
            using var lease = await _access.AcquireStreamAsync(owner, record.Request, token).ConfigureAwait(false);
            await foreach (var streamEvent in _runtime.StreamAsync(record.Request, token)
                               .WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (completed || streamEvent is null)
                    throw ProtocolViolation();
                switch (streamEvent.Kind)
                {
                    case AiStreamEventKind.TextDelta when streamEvent.Text is not null && IsWellFormed(streamEvent.Text):
                        AppendDelta(record.Task.Id, streamEvent, token);
                        break;
                    case AiStreamEventKind.Completed when streamEvent.Text is null:
                        completed = true;
                        break;
                    default:
                        throw ProtocolViolation();
                }
            }
            if (!completed)
                throw ProtocolViolation();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (AiException exception)
        {
            error = Enum.IsDefined(exception.Code) ? exception.Code : AiErrorCode.ProviderFailure;
        }
        catch (Exception)
        {
            // Provider details, exception text and credentials must never enter durable state.
            error = AiErrorCode.ProviderFailure;
        }
        lock (_gate)
        {
            // If persistence failed during streaming, leave the durable Running record alone.
            // A subsequent startup will conservatively recover it as Interrupted.
            if (_fault is not null)
                return;
            var current = _tasks[record.Task.Id];
            if (_stopping)
                ChangeStatus(current, AiTaskStatus.Interrupted);
            else if (current.Task.Status == AiTaskStatus.CancellationRequested)
                ChangeStatus(current, AiTaskStatus.Cancelled);
            else if (error is not null)
                ChangeStatus(current, AiTaskStatus.Failed, error);
            else if (completed)
            {
                var events = current.Events.Append(new AiTaskEvent(current.Events.Length + 1,
                    new AiStreamEvent(AiStreamEventKind.Completed))).ToArray();
                ChangeStatus(current with { Events = events }, AiTaskStatus.Completed);
            }
            else
                ChangeStatus(current, AiTaskStatus.Failed, AiErrorCode.ProviderFailure);
        }
    }

    private void AppendDelta(Guid taskId, AiStreamEvent streamEvent, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var current = _tasks[taskId];
            if (_stopping || current.Task.Status == AiTaskStatus.CancellationRequested)
                throw new OperationCanceledException(token);
            if (_fault is not null)
                throw new InvalidOperationException("The durable task store is unavailable.");
            // Reserve a final record for the completion event. Empty deltas also count toward the cap.
            var text = streamEvent.Text!;
            if (current.Events.Sum(item => (long)(item.Value.Text?.Length ?? 0)) + text.Length >
                    _options.MaximumOutputCharacters)
                throw Limit("The durable output limit was reached.");
            var events = current.Events.ToList();
            // The desktop default preserves every provider delta. Constrained transports can split
            // large deltas without changing the concatenated text or cutting a surrogate pair.
            var offset = 0;
            do
            {
                if (events.Count >= _options.MaximumEvents - 1)
                    throw Limit("The durable output limit was reached.");
                var count = Math.Min(text.Length - offset, _options.MaximumEventCharacters);
                if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
                    count--;
                events.Add(new AiTaskEvent(events.Count + 1,
                    new AiStreamEvent(AiStreamEventKind.TextDelta, text.Substring(offset, count))));
                offset += count;
            } while (offset < text.Length);
            ChangeStatus(current with { Events = events.ToArray() }, AiTaskStatus.Running);
        }
    }

    private OperationRecord ChangeStatus(OperationRecord record, AiTaskStatus status, AiErrorCode? error = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < record.Task.UpdatedAt)
            now = record.Task.UpdatedAt;
        var updated = record with
        {
            Task = record.Task with
            {
                Status = status, ErrorCode = error, UpdatedAt = now, EventCount = record.Events.Length
            }
        };
        Persist(() => _store.ReplaceOperation(updated));
        _tasks[updated.Task.Id] = updated;
        return updated;
    }

    private void Recover()
    {
        foreach (var record in _store.ReadSessions(_options.MaximumSessions))
        {
            var session = record.Session;
            ValidateStoredOwner(record.OwnerClientId, record.OwnerBinding);
            if (session is null || session.Id == Guid.Empty)
                throw new InvalidDataException("Invalid stored session.");
            ValidateScope(session.ProviderId, session.ModelId, session.AccountId);
            _sessions.Add(session.Id, record);
        }
        var sequences = new HashSet<long>();
        foreach (var record in _store.ReadOperations(_options.MaximumTasks))
        {
            ValidateStoredOwner(record.OwnerClientId, record.OwnerBinding);
            var task = record.Task;
            var request = record.Request;
            var events = record.Events;
            if (task is null || request is null || events is null || task.Id == Guid.Empty ||
                task.UpdatedAt < task.CreatedAt || !Enum.IsDefined(task.Status) || !Enum.IsDefined(task.Priority) ||
                task.EventCount != events.Length || events.Length > _options.MaximumEvents ||
                (task.Status == AiTaskStatus.Failed) != (task.ErrorCode is not null) ||
                (task.ErrorCode is { } code && !Enum.IsDefined(code)) ||
                (task.Status == AiTaskStatus.Queued && events.Length != 0) ||
                record.Sequence <= 0 || !sequences.Add(record.Sequence) ||
                !_sessions.TryGetValue(task.SessionId, out var session) ||
                session.OwnerClientId != record.OwnerClientId || session.OwnerBinding != record.OwnerBinding ||
                request.RequestId == Guid.Empty || request.SessionId is not null ||
                request.ProviderId != session.Session.ProviderId || request.ModelId != session.Session.ModelId ||
                request.AccountId != session.Session.AccountId)
                throw new InvalidDataException("Invalid stored task.");
            _ = ValidateMessages(request.Messages, request.RequiredCapabilities);
            long outputCharacters = 0;
            for (var index = 0; index < events.Length; index++)
            {
                var item = events[index];
                var isCompletion = task.Status == AiTaskStatus.Completed && index == events.Length - 1;
                if (item is null || item.Value is null || item.Sequence != index + 1 ||
                    (isCompletion
                        ? item.Value.Kind != AiStreamEventKind.Completed || item.Value.Text is not null
                        : item.Value.Kind != AiStreamEventKind.TextDelta || item.Value.Text is null ||
                            item.Value.Text.Length > _options.MaximumEventCharacters || !IsWellFormed(item.Value.Text)))
                    throw new InvalidDataException("Invalid persisted event sequence.");
                outputCharacters += item.Value.Text?.Length ?? 0;
            }
            if (outputCharacters > _options.MaximumOutputCharacters ||
                (task.Status == AiTaskStatus.Completed && events.Length == 0) ||
                (task.Status != AiTaskStatus.Completed && events.Length >= _options.MaximumEvents))
                throw new InvalidDataException("Invalid durable output.");
            _tasks.Add(task.Id, record);
            _sequence = Math.Max(_sequence, record.Sequence);
        }

        if (_sessions.Values.GroupBy(record => (record.OwnerClientId, record.OwnerBinding))
                .Any(group => group.Count() > _options.MaximumSessionsPerOwner) ||
            _tasks.Values.GroupBy(record => (record.OwnerClientId, record.OwnerBinding))
                .Any(group => group.Count() > _options.MaximumTasksPerOwner))
            throw new InvalidDataException("Stored records exceed the configured owner quota.");

        // Finish validating every record before recovery mutates the store.
        foreach (var record in _tasks.Values.Where(record => record.Task.Status is AiTaskStatus.Running
                     or AiTaskStatus.CancellationRequested).ToArray())
            ChangeStatus(record, AiTaskStatus.Interrupted);
    }

    private static void ValidateStoredOwner(string clientId, string binding)
    {
        if (!AiClientCredential.IsValidClientId(clientId) || binding is not { Length: 64 } ||
            !binding.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid persisted owner binding.");
    }

    private AiMessage[] ValidateMessages(IReadOnlyList<AiMessage> messages, AiCapabilities capabilities)
    {
        if ((capabilities & ~(AiCapabilities.Text | AiCapabilities.Streaming)) != 0)
            throw new AiException(AiErrorCode.CapabilityNotSupported, "Durable tasks support text streaming only.");
        if (messages is null || messages.Count == 0 || messages.Count > _options.MaximumMessages)
            throw Invalid("The message count is invalid.");
        var copy = messages.ToArray();
        if (copy.Length == 0 || copy.Length > _options.MaximumMessages ||
            copy.Any(message => message is null || message.Text is null || !IsWellFormed(message.Text) ||
                !Enum.IsDefined(message.Role) || message.Role == AiRole.Tool) ||
            copy.Sum(message => (long)message.Text.Length) > _options.MaximumRequestCharacters)
            throw Invalid("The messages are invalid or exceed the task size limit.");
        return copy;
    }

    private SessionRecord FindSession(AiServiceClientRegistration owner, Guid sessionId)
    {
        var binding = VerifyPrincipal(owner);
        if (!_sessions.TryGetValue(sessionId, out var record) ||
            !IsOwner(record.OwnerClientId, record.OwnerBinding, owner, binding))
            throw Denied();
        AuthorizeSession(owner, record.Session);
        return record;
    }

    private OperationRecord FindTask(AiServiceClientRegistration owner, Guid taskId)
    {
        var binding = VerifyPrincipal(owner);
        if (!_tasks.TryGetValue(taskId, out var record) ||
            !IsOwner(record.OwnerClientId, record.OwnerBinding, owner, binding))
            throw Denied();
        _access.AuthorizeStream(owner, record.Request);
        return record;
    }

    private string VerifyPrincipal(AiServiceClientRegistration owner)
    {
        if (owner is null || !ReferenceEquals(_access.FindClient(owner.Credential.ClientId), owner))
            throw Denied();
        return owner.Credential.GetOwnershipBinding();
    }

    private static bool IsOwner(string id, string binding, AiServiceClientRegistration owner, string ownerBinding) =>
        StringComparer.Ordinal.Equals(id, owner.Credential.ClientId) &&
        StringComparer.Ordinal.Equals(binding, ownerBinding);

    private void AuthorizeSession(AiServiceClientRegistration owner, AiTaskSession session) =>
        _access.AuthorizeStream(owner, new AiRequest(Guid.Empty, session.ProviderId, session.ModelId,
            [], session.AccountId));

    private static bool CanAccess(Action action)
    {
        try { action(); return true; }
        catch (AiException exception) when (exception.Code == AiErrorCode.AuthorizationDenied) { return false; }
    }

    private static void ValidateScope(string providerId, string modelId, string? accountId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 256 || !IsWellFormed(providerId) ||
            string.IsNullOrWhiteSpace(modelId) || modelId.Length > 256 || !IsWellFormed(modelId) ||
            (accountId is not null && (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 256 || !IsWellFormed(accountId))))
            throw Invalid("The provider, model or account scope is invalid.");
    }

    private static bool IsWellFormed(string value)
    {
        // JSON must preserve every UTF-16 code unit. Reject unpaired surrogates instead of
        // letting the serializer silently replace them.
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index]))
                continue;
            if (!char.IsHighSurrogate(value[index]) || ++index >= value.Length ||
                !char.IsLowSurrogate(value[index]))
                return false;
        }
        return true;
    }

    private void Persist(Action action)
    {
        try { action(); }
        catch (Exception exception)
        {
            // Even an ambiguous filesystem outcome must prevent further dispatch.
            _fault ??= exception;
            WakeWorker();
            throw;
        }
    }

    private void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(_stopping, this);
        if (_fault is not null)
            throw new AiException(AiErrorCode.ProviderUnavailable, "The durable task store is unavailable.");
    }

    private void WakeWorker()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    private static AiException Invalid(string message) => new(AiErrorCode.InvalidRequest, message);
    private static AiException Limit(string message) => new(AiErrorCode.RateLimited, message);
    private static AiException Denied() => new(AiErrorCode.AuthorizationDenied, "The task or session is not accessible.");
    private static AiException ProtocolViolation() => new(AiErrorCode.ProviderProtocolViolation,
        "The provider stream did not follow the expected event contract.");
}
