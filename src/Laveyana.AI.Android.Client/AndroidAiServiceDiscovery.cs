using System.Runtime.CompilerServices;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Client;

namespace Laveyana.AI.Android.Client;

/// <summary>Exact host identity. PackageVisibilityGuaranteed may only be set for a correctly merged manifest
/// with a query for PackageName (or another independently guaranteed visibility mechanism).</summary>
public sealed record AndroidAiServiceOptions(string PackageName, string ServiceClassName, AndroidSignerPin SigningCertificate,
    bool PackageVisibilityGuaranteed = false, int BindingTimeoutMilliseconds = 5000);

/// <summary>Finds a pinned service and performs an authenticated protocol probe before returning a client.</summary>
public sealed class AndroidAiServiceDiscovery : IAiServiceDiscovery
{
    private readonly AndroidBinderAiClient _client;
    public AndroidAiServiceDiscovery(Context context, AndroidAiServiceOptions options) => _client = new(context, options);

    public async ValueTask<AiServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var response = await connection.CallAsync(new(AndroidAiCommand.Ping), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response == new AndroidAiReply(AndroidAiReplyKind.Ready)) return new(AiServiceStatus.Available, _client);
            return new(response.Error == AiErrorCode.AuthorizationDenied ? AiServiceStatus.AccessDenied : AiServiceStatus.Incompatible);
        }
        catch (AiServiceConnectionException exception) { return new(exception.Status); }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return new(AiServiceStatus.Unavailable); }
    }
}

/// <summary>Binder-backed IAiClient. Binds each invocation, performs one start, then polls bounded event frames.</summary>
public sealed partial class AndroidBinderAiClient : AiAttachmentWireClient, IAiClient
{
    private readonly Context _context;
    private readonly AndroidAiServiceOptions _options;
    public AndroidBinderAiClient(Context context, AndroidAiServiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.SigningCertificate);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.PackageName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ServiceClassName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BindingTimeoutMilliseconds);
        _context = context.ApplicationContext ?? context;
        _options = options;
    }

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(string providerId, CancellationToken cancellationToken = default)
    {
        using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var operation = await StartAsync(connection, new(AndroidAiCommand.Catalog, ProviderId: providerId), cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<AiModel>? catalog = null;
            while (true)
            {
                var reply = await PollAsync(connection, operation, cancellationToken).ConfigureAwait(false);
                switch (reply.Kind)
                {
                    case AndroidAiReplyKind.Catalog when catalog is null && reply.Models is not null: catalog = reply.Models; break;
                    case AndroidAiReplyKind.Finished when catalog is not null: return catalog;
                    default: throw ProtocolError();
                }
            }
        }
        finally { await CancelBestEffortAsync(connection, operation).ConfigureAwait(false); }
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var operation = await StartAsync(connection, new(AndroidAiCommand.Stream, Request: request), cancellationToken).ConfigureAwait(false);
        try
        {
            var completed = false;
            while (true)
            {
                var reply = await PollAsync(connection, operation, cancellationToken).ConfigureAwait(false);
                if (reply.Kind == AndroidAiReplyKind.Finished && completed) yield break;
                if (reply.Kind != AndroidAiReplyKind.Event || reply.Event is not { } value || completed || !Enum.IsDefined(value.Kind))
                    throw ProtocolError();
                completed = value.Kind == AiStreamEventKind.Completed;
                yield return value;
            }
        }
        finally { await CancelBestEffortAsync(connection, operation).ConfigureAwait(false); }
    }

    internal async Task<BindingConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var packages = _context.PackageManager ?? throw Failure(AiServiceStatus.Unavailable);
        PackageInfo info;
        try { info = packages.GetPackageInfo(_options.PackageName, PackageInfoFlags.SigningCertificates) ?? throw Failure(AiServiceStatus.Unavailable); }
        catch (PackageManager.NameNotFoundException)
        {
            // Android hides packages absent from the caller's visibility scope. Absence is reliable only in a verified deployment.
            throw Failure(_options.PackageVisibilityGuaranteed ? AiServiceStatus.NotInstalled : AiServiceStatus.Unavailable);
        }
        var signers = info.SigningInfo?.GetApkContentsSigners()?.Select(signer => signer.ToByteArray() ?? []).ToArray();
        if (!_options.SigningCertificate.Matches(signers) || info.SharedUserId is not null) throw Failure(AiServiceStatus.AccessDenied);
        using var component = new ComponentName(_options.PackageName, _options.ServiceClassName);
        try
        {
            var service = packages.GetServiceInfo(component, 0);
            if (service?.Exported != true || string.IsNullOrWhiteSpace(service.Permission)) throw Failure(AiServiceStatus.Incompatible);
        }
        catch (PackageManager.NameNotFoundException) { throw Failure(AiServiceStatus.Incompatible); }
        using var intent = new Intent().SetComponent(component);
        var connection = new BindingConnection(_context);
        try
        {
            // Android requires unbind even if BindService returns false.
            connection.MarkBound();
            if (!_context.BindService(intent, connection, Bind.AutoCreate)) throw Failure(AiServiceStatus.Unavailable);
            await connection.Readiness.WaitAsync(TimeSpan.FromMilliseconds(_options.BindingTimeoutMilliseconds), cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Java.Lang.SecurityException) { connection.Dispose(); throw Failure(AiServiceStatus.AccessDenied); }
        catch (TimeoutException) { connection.Dispose(); throw Failure(AiServiceStatus.Unavailable); }
        catch { connection.Dispose(); throw; }
    }

    private static async Task<Guid> StartAsync(BindingConnection connection, AndroidAiCall call, CancellationToken cancellationToken)
    {
        var reply = await connection.CallAsync(call, cancellationToken).ConfigureAwait(false);
        if (reply.Kind == AndroidAiReplyKind.Error) throw AndroidAiProtocol.ToException(reply);
        if (reply.Kind != AndroidAiReplyKind.Started || reply.OperationId == Guid.Empty) throw ProtocolError();
        return reply.OperationId;
    }

    private static async Task<AndroidAiReply> PollAsync(BindingConnection connection, Guid operation, CancellationToken cancellationToken)
    {
        while (true)
        {
            var reply = await connection.CallAsync(new(AndroidAiCommand.Poll, operation), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (reply.Kind == AndroidAiReplyKind.Error) throw AndroidAiProtocol.ToException(reply);
            if (reply.OperationId != operation) throw ProtocolError();
            if (reply.Kind != AndroidAiReplyKind.Pending) return reply;
            await Task.Delay(AndroidAiProtocol.PollIntervalMilliseconds, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask CancelBestEffortAsync(BindingConnection connection, Guid operation)
    {
        try { await connection.CallAsync(new(AndroidAiCommand.Cancel, operation), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { /* A disconnected or expired operation cannot be replayed. The host enforces expiration. */ }
    }

    private static AiException ProtocolError() => new(AiErrorCode.ProviderProtocolViolation, "Unexpected Binder response.");
    internal static AiServiceConnectionException Failure(AiServiceStatus status) => new(status, $"Cannot use the Android AI service ({status}).");
}

internal sealed class BindingConnection(Context context) : Java.Lang.Object, IServiceConnection
{
    private readonly TaskCompletionSource<IBinder> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Binder _liveness = new();
    private int _bound;
    private int _disconnected;
    public Task<IBinder> Readiness => _ready.Task;
    public void MarkBound() => Volatile.Write(ref _bound, 1);
    public void OnServiceConnected(ComponentName? name, IBinder? service)
    {
        if (service is null) Disconnect(AiServiceStatus.Incompatible);
        else if (Volatile.Read(ref _disconnected) == 0) _ready.TrySetResult(service);
    }
    public void OnServiceDisconnected(ComponentName? name) => Disconnect(AiServiceStatus.Unavailable);
    public void OnBindingDied(ComponentName? name) => Disconnect(AiServiceStatus.Unavailable);
    public void OnNullBinding(ComponentName? name) => Disconnect(AiServiceStatus.Unavailable);
    private void Disconnect(AiServiceStatus status)
    {
        Volatile.Write(ref _disconnected, 1);
        _ready.TrySetException(AndroidBinderAiClient.Failure(status));
    }

    public async Task<AndroidAiReply> CallAsync(AndroidAiCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var binder = await Readiness.ConfigureAwait(false);
        // Synchronous Binder calls run off the UI thread, and the host never waits for a provider inside OnTransact.
        // If a start commits during cancellation, preserve its returned operation ID for best-effort cleanup.
        return await Task.Run(() => Transact(binder, call), cancellationToken).ConfigureAwait(false);
    }

    private AndroidAiReply Transact(IBinder binder, AndroidAiCall call)
    {
        if (Volatile.Read(ref _disconnected) != 0) throw AndroidBinderAiClient.Failure(AiServiceStatus.Unavailable);
        try
        {
            using var request = Parcel.Obtain();
            using var response = Parcel.Obtain();
            try
            {
                request.WriteInterfaceToken(AndroidAiProtocol.Descriptor);
                request.WriteByteArray(AndroidAiProtocol.Encode(call));
                request.WriteStrongBinder(call.Command is AndroidAiCommand.Catalog or AndroidAiCommand.Stream or AndroidAiCommand.StreamRich ? _liveness : null);
                if (!binder.Transact(AndroidAiProtocol.TransactionCode, request, response, TransactionFlags.None))
                    throw AndroidBinderAiClient.Failure(AiServiceStatus.Incompatible);
                response.ReadException();
                if (response.DataSize() > AndroidAiProtocol.MaximumParcelBytes)
                    throw AndroidBinderAiClient.Failure(AiServiceStatus.Incompatible);
                var result = AndroidAiProtocol.Decode<AndroidAiReply>(response.CreateByteArray());
                if (response.DataAvail() != 0 || (call.Command != AndroidAiCommand.Task && result.TaskResult is not null) ||
                    (call.Command != AndroidAiCommand.Attachment && result.AttachmentResult is not null))
                    throw AndroidBinderAiClient.Failure(AiServiceStatus.Incompatible);
                return result;
            }
            finally { request.Recycle(); response.Recycle(); }
        }
        catch (Java.Lang.SecurityException) { throw AndroidBinderAiClient.Failure(AiServiceStatus.AccessDenied); }
        catch (RemoteException) { throw AndroidBinderAiClient.Failure(AiServiceStatus.Unavailable); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Volatile.Write(ref _disconnected, 1);
            if (Interlocked.Exchange(ref _bound, 0) != 0)
            {
                try { context.UnbindService(this); }
                catch (Java.Lang.IllegalArgumentException) { /* Already unbound. */ }
            }
            _liveness.Dispose();
        }
        base.Dispose(disposing);
    }
}
