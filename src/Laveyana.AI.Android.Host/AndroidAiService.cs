using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;

namespace Laveyana.AI.Android.Host;

public sealed record AndroidClientGrant(string PackageName, AndroidSignerPin SigningCertificate, string ClientId);

/// <summary>Base class for an application's explicitly declared bound Android AI service.</summary>
/// <remarks>The concrete service must be exported under an explicit component, protected by a signature permission,
/// and running in the host application's process/UID. Runtime configuration and package grants belong to that app.</remarks>
public abstract class AndroidAiService : Service
{
    private readonly object _transportGate = new();
    private AndroidAiDispatcher? _dispatcher;
    private AiDurableTaskService? _durableTasks;
    private AiAttachmentStore? _attachmentStore;
    private ServiceBinder? _binder;
    private Task _stopTask = Task.CompletedTask;

    protected abstract IAiClient CreateRuntime();
    protected abstract AiServiceAccessControl CreateAccessControl();
    protected abstract IEnumerable<AndroidClientGrant> GetClientGrants();

    /// <summary>Bound-only hosts start automatically. Explicitly activated hosts can opt out.</summary>
    protected virtual bool StartTransportOnCreate => true;

    /// <summary>Enable only when client registration IDs/secrets are durably and securely provisioned.</summary>
    protected virtual bool EnableDurableTasks => false;

    /// <summary>Explicit registered client IDs allowed to transfer temporary files. Empty disables transfer.</summary>
    protected virtual IEnumerable<string> GetAttachmentClientIds() => [];

    /// <summary>Optional authenticated rich client factory for the current transport generation.
    /// A returned client must enforce admission and authorization using the supplied registration.</summary>
    protected virtual Func<AiServiceClientRegistration, IAiRichClient?>? CreateRichClientFactory(
        AiServiceAccessControl access, AiAttachmentStore? attachments) => null;

    protected virtual AiTaskOptions CreateDurableTaskOptions() =>
        new() { MaximumEventCharacters = AndroidAiProtocol.MaximumDurableEventCharacters };

    public override void OnCreate()
    {
        base.OnCreate();
        if (StartTransportOnCreate) StartTransport();
    }

    /// <summary>Activate one generation. A previous generation must finish cooperative shutdown first.</summary>
    protected void StartTransport()
    {
        lock (_transportGate)
        {
            if (_dispatcher is not null) return;
            if (!_stopTask.IsCompletedSuccessfully)
                throw new InvalidOperationException("The previous Android AI transport has not shut down successfully.");

            var access = CreateAccessControl();
            var grants = GetClientGrants().ToDictionary(grant => grant.PackageName, StringComparer.Ordinal);
            if (grants.Values.Any(grant => string.IsNullOrWhiteSpace(grant.PackageName) || grant.SigningCertificate is null ||
                access.FindClient(grant.ClientId) is null) || grants.Values.Select(grant => grant.ClientId).Distinct(StringComparer.Ordinal).Count() != grants.Count)
                throw new InvalidOperationException("Android clients require a unique package and explicit service registration.");

            var runtime = CreateRuntime();
            var packages = PackageManager ?? throw new InvalidOperationException("Package manager is unavailable.");
            AiDurableTaskService? tasks = null;
            AiAttachmentStore? attachments = null;
            AndroidAiDispatcher? dispatcher = null;
            try
            {
                if (EnableDurableTasks)
                {
                    var options = CreateDurableTaskOptions() ??
                        throw new InvalidOperationException("Durable task options are unavailable.");
                    if (options.MaximumEventCharacters > AndroidAiProtocol.MaximumDurableEventCharacters ||
                        options.MaximumSessionsPerOwner > AndroidAiProtocol.MaximumDurableSessionsPerOwner ||
                        options.MaximumTasksPerOwner > AndroidAiProtocol.MaximumDurableTasksPerOwner)
                        throw new InvalidOperationException("Durable task limits exceed the Binder response budget.");
                    // Private app data, excluded from Android auto-backup. Never use public/external storage.
                    var privatePath = NoBackupFilesDir?.AbsolutePath ??
                        throw new InvalidOperationException("Private application storage is unavailable.");
                    tasks = new AiDurableTaskService(runtime, access, Path.Combine(privatePath, "ai-tasks"), options);
                }
                var attachmentClientIds = GetAttachmentClientIds().Distinct(StringComparer.Ordinal).ToArray();
                if (attachmentClientIds.Length > 0)
                {
                    if (attachmentClientIds.Any(id => !grants.Values.Any(grant => grant.ClientId == id)))
                        throw new InvalidOperationException("Attachment grants must target trusted Android clients.");
                    var privatePath = NoBackupFilesDir?.AbsolutePath ??
                        throw new InvalidOperationException("Private application storage is unavailable.");
                    attachments = new AiAttachmentStore(Path.Combine(privatePath, "ai-attachments"), access, attachmentClientIds);
                }
                dispatcher = new AndroidAiDispatcher(runtime, access, durableTasks: tasks, attachments: attachments,
                    richClientFactory: CreateRichClientFactory(access, attachments));
                var binder = new ServiceBinder(packages, grants, access, dispatcher);
                _durableTasks = tasks;
                _attachmentStore = attachments;
                _dispatcher = dispatcher;
                Volatile.Write(ref _binder, binder);
            }
            catch
            {
                dispatcher?.StopAccepting();
                _stopTask = Task.Run(() => CleanupAsync(dispatcher, tasks, attachments));
                throw;
            }
        }
    }

    /// <summary>Invalidate all existing Binder handles immediately; wait for cooperative execution
    /// and durable writer shutdown before restarting this service generation.</summary>
    protected Task StopTransportAsync()
    {
        lock (_transportGate)
        {
            var dispatcher = _dispatcher;
            var tasks = _durableTasks;
            var attachments = _attachmentStore;
            if (dispatcher is null) return _stopTask;
            // Do not wait on a Binder transaction or provider callback on the Android main thread.
            dispatcher.StopAccepting();
            var oldBinder = Interlocked.Exchange(ref _binder, null);
            oldBinder?.Invalidate();
            _dispatcher = null;
            _durableTasks = null;
            _attachmentStore = null;
            _stopTask = Task.Run(() => CleanupAsync(dispatcher, tasks, attachments));
            return _stopTask;
        }
    }

    private static async Task CleanupAsync(AndroidAiDispatcher? dispatcher, AiDurableTaskService? tasks, AiAttachmentStore? attachments)
    {
        // Request both cancellations without letting an uncooperative stream delay stopping durable work.
        var transient = dispatcher is null ? Task.CompletedTask : dispatcher.DisposeAsync().AsTask();
        var durable = tasks is null ? Task.CompletedTask : tasks.DisposeAsync().AsTask();
        try { await Task.WhenAll(transient, durable).ConfigureAwait(false); }
        finally { attachments?.Dispose(); }
    }

    public override IBinder? OnBind(Intent? intent) => Volatile.Read(ref _binder);

    public override void OnDestroy()
    {
        _ = ObserveStopAsync(StopTransportAsync());
        base.OnDestroy();
    }

    private static async Task ObserveStopAsync(Task stop)
    {
        try { await stop.ConfigureAwait(false); }
        catch (Exception) { /* Stopped generations remain invalidated; never silently reactivate. */ }
    }

    private sealed class ServiceBinder(PackageManager packages, IReadOnlyDictionary<string, AndroidClientGrant> grants,
        AiServiceAccessControl access, AndroidAiDispatcher dispatcher) : Binder
    {
        private int _invalidated;
        public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);

        protected override bool OnTransact(int code, Parcel data, Parcel? reply, int flags)
        {
            if (code != AndroidAiProtocol.TransactionCode) return base.OnTransact(code, data, reply, flags);
            if (reply is null || flags != 0) return false;
            AndroidAiReply response;
            DeathLease? death = null;
            try
            {
                if (Volatile.Read(ref _invalidated) != 0)
                    throw new AiException(AiErrorCode.ProviderUnavailable, "The service generation is disabled.");
                // The Binder caller UID is valid only on this transaction thread; never read it in a provider task.
                var uid = CallingUid;
                AndroidAiPrincipal principal;
                var identity = ClearCallingIdentity();
                try { principal = ResolvePrincipal(uid); }
                finally { RestoreCallingIdentity(identity); }
                if (data.DataSize() > AndroidAiProtocol.MaximumParcelBytes)
                    throw new AiException(AiErrorCode.InvalidRequest, "Binder request is too large.");
                data.EnforceInterface(AndroidAiProtocol.Descriptor);
                var call = AndroidAiProtocol.Decode<AndroidAiCall>(data.CreateByteArray());
                var liveness = data.ReadStrongBinder();
                if (data.DataAvail() != 0)
                    throw new AiException(AiErrorCode.InvalidRequest, "Unexpected Binder request data.");
                if (call.Command is AndroidAiCommand.Catalog or AndroidAiCommand.Stream or AndroidAiCommand.StreamRich)
                {
                    if (liveness is null) throw new AiException(AiErrorCode.InvalidRequest, "Client death token is required.");
                    death = new DeathLease(liveness);
                }
                else if (liveness is not null) throw new AiException(AiErrorCode.InvalidRequest, "Unexpected client death token.");
                var token = death?.Token ?? default;
                var lease = death;
                death = null; // Dispatcher takes ownership even if it rejects the call.
                response = dispatcher.Dispatch(principal, call, token, lease);
            }
            catch (AiException exception) { response = new(AndroidAiReplyKind.Error, Error: exception.Code); }
            catch (Exception) { response = new(AndroidAiReplyKind.Error, Error: AiErrorCode.AuthorizationDenied); }
            finally { death?.Dispose(); }
            reply.WriteNoException();
            reply.WriteByteArray(AndroidAiProtocol.Encode(response));
            return true;
        }

        private AndroidAiPrincipal ResolvePrincipal(int uid)
        {
            var names = packages.GetPackagesForUid(uid);
            // Reject shared UIDs, even if one package has an allowed certificate.
            if (names is not { Length: 1 } || !grants.TryGetValue(names[0], out var grant))
                throw new AiException(AiErrorCode.AuthorizationDenied, "Unknown Binder caller.");
            var info = packages.GetPackageInfo(grant.PackageName, PackageInfoFlags.SigningCertificates);
            var signers = info?.SigningInfo?.GetApkContentsSigners()?.Select(signer => signer.ToByteArray() ?? []).ToArray();
            if (info is null || info.ApplicationInfo?.Uid != uid || info.SharedUserId is not null || !grant.SigningCertificate.Matches(signers) || access.FindClient(grant.ClientId) is not { } registration)
                throw new AiException(AiErrorCode.AuthorizationDenied, "Binder package identity could not be verified.");
            return new AndroidAiPrincipal(uid, registration);
        }
    }

    private sealed class DeathLease : Java.Lang.Object, IBinderDeathRecipient
    {
        private readonly IBinder _binder;
        private readonly CancellationTokenSource _death = new();
        private readonly object _gate = new();
        private bool _closed;
        private Task? _cancelTask;
        public DeathLease(IBinder binder)
        {
            _binder = binder;
            try { binder.LinkToDeath(this, 0); }
            catch { _death.Dispose(); throw; }
        }
        public CancellationToken Token => _death.Token;
        public void BinderDied()
        {
            lock (_gate)
            {
                if (!_closed) _cancelTask ??= _death.CancelAsync();
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Task? cancellation;
                lock (_gate)
                {
                    if (_closed) return;
                    _closed = true;
                    cancellation = _cancelTask;
                }
                try { _binder.UnlinkToDeath(this, 0); }
                catch (Exception) { /* Already disconnected. */ }
                if (cancellation is null) _death.Dispose();
                else _ = DisposeCancellationAsync(cancellation);
            }
            base.Dispose(disposing);
        }
        private async Task DisposeCancellationAsync(Task cancellation)
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception) { /* Cancellation callback failures must not leak the registration. */ }
            finally { _death.Dispose(); }
        }
    }
}
