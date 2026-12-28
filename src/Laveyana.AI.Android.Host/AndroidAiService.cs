using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Security;

namespace Laveyana.AI.Android.Host;

public sealed record AndroidClientGrant(string PackageName, AndroidSignerPin SigningCertificate, string ClientId);

/// <summary>Base class for an application's explicitly declared bound Android AI service.</summary>
/// <remarks>The concrete service must be exported under an explicit component, protected by a signature permission,
/// and running in the host application's process/UID. Runtime configuration and package grants belong to that app.</remarks>
public abstract class AndroidAiService : Service
{
    private AndroidAiDispatcher? _dispatcher;
    private ServiceBinder? _binder;

    protected abstract IAiClient CreateRuntime();
    protected abstract AiServiceAccessControl CreateAccessControl();
    protected abstract IEnumerable<AndroidClientGrant> GetClientGrants();

    public override void OnCreate()
    {
        base.OnCreate();
        var access = CreateAccessControl();
        var grants = GetClientGrants().ToDictionary(grant => grant.PackageName, StringComparer.Ordinal);
        if (grants.Values.Any(grant => string.IsNullOrWhiteSpace(grant.PackageName) || grant.SigningCertificate is null ||
            access.FindClient(grant.ClientId) is null) || grants.Values.Select(grant => grant.ClientId).Distinct(StringComparer.Ordinal).Count() != grants.Count)
            throw new InvalidOperationException("Android clients require a unique package and explicit service registration.");
        _dispatcher = new AndroidAiDispatcher(CreateRuntime(), access);
        _binder = new ServiceBinder(PackageManager ?? throw new InvalidOperationException("Package manager is unavailable."), grants, access, _dispatcher);
    }

    public override IBinder? OnBind(Intent? intent) => _binder;

    public override void OnDestroy()
    {
        _dispatcher?.Dispose();
        _dispatcher = null;
        _binder = null;
        base.OnDestroy();
    }

    private sealed class ServiceBinder(PackageManager packages, IReadOnlyDictionary<string, AndroidClientGrant> grants,
        AiServiceAccessControl access, AndroidAiDispatcher dispatcher) : Binder
    {
        protected override bool OnTransact(int code, Parcel data, Parcel? reply, int flags)
        {
            if (code != AndroidAiProtocol.TransactionCode) return base.OnTransact(code, data, reply, flags);
            if (reply is null || flags != 0) return false;
            AndroidAiReply response;
            DeathLease? death = null;
            try
            {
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
                if (call.Command is AndroidAiCommand.Catalog or AndroidAiCommand.Stream)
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
