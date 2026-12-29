using System.Collections.Frozen;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Security;

/// <summary>One registered provider instance bound to a single configured account or local environment.</summary>
public sealed record AiServiceProviderBinding(
    string ProviderId,
    string? AccountId = null,
    int MaximumConcurrentOperations = 1,
    int MaximumQueuedOperations = 8);

public sealed record AiProviderPermission(
    string ProviderId,
    bool AllowModelDiscovery = true,
    bool AllowStreaming = true);

/// <summary>Immutable client registration and its explicit provider grants.</summary>
public sealed class AiServiceClientRegistration
{
    internal FrozenDictionary<string, AiProviderPermission> Permissions { get; }

    public AiServiceClientRegistration(
        AiClientCredential credential,
        IEnumerable<AiProviderPermission> permissions,
        int maximumOutstandingOperations = 4)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumOutstandingOperations);
        Credential = credential;
        MaximumOutstandingOperations = maximumOutstandingOperations;

        var grants = new Dictionary<string, AiProviderPermission>(StringComparer.Ordinal);
        foreach (var permission in permissions)
        {
            if (permission is null || string.IsNullOrWhiteSpace(permission.ProviderId) ||
                !grants.TryAdd(permission.ProviderId, permission))
            {
                throw new ArgumentException("Provider permissions must have unique nonempty identifiers.", nameof(permissions));
            }
        }

        Permissions = grants.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public AiClientCredential Credential { get; }
    public int MaximumOutstandingOperations { get; }
}

/// <summary>Authenticates registered clients and enforces per-instance account bindings and admission limits.</summary>
/// <remarks>Configuration is an immutable snapshot. Replace it and restart the host to revoke a grant or credential.
/// The scheduler bounds both admitted operations and active operations per provider. The host also bounds IPC connections.</remarks>
public sealed class AiServiceAccessControl
{
    private readonly FrozenDictionary<string, ClientGate> _clients;
    private readonly FrozenDictionary<string, ProviderGate> _providers;

    public AiServiceAccessControl(
        IEnumerable<AiServiceProviderBinding> providers,
        IEnumerable<AiServiceClientRegistration> clients)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(clients);

        var providerGates = new Dictionary<string, ProviderGate>(StringComparer.Ordinal);
        foreach (var binding in providers)
        {
            if (binding is null || string.IsNullOrWhiteSpace(binding.ProviderId) ||
                (binding.AccountId is not null && string.IsNullOrWhiteSpace(binding.AccountId)) ||
                binding.MaximumConcurrentOperations <= 0 ||
                binding.MaximumQueuedOperations < 0 ||
                (long)binding.MaximumConcurrentOperations + binding.MaximumQueuedOperations > int.MaxValue)
            {
                throw new ArgumentException("Invalid provider binding or admission limits.", nameof(providers));
            }

            if (!providerGates.TryAdd(binding.ProviderId, new ProviderGate(binding)))
            {
                throw new ArgumentException("Duplicate provider binding.", nameof(providers));
            }
        }

        _providers = providerGates.ToFrozenDictionary(StringComparer.Ordinal);

        var registrations = new Dictionary<string, ClientGate>(StringComparer.Ordinal);
        foreach (var registration in clients)
        {
            if (registration is null || registrations.ContainsKey(registration.Credential.ClientId) ||
                registrations.Values.Any(existing => existing.Registration.Credential.UsesSameSecret(registration.Credential)))
            {
                throw new ArgumentException("Each client must have a unique identifier and an independently provisioned secret.", nameof(clients));
            }

            registrations.Add(registration.Credential.ClientId, new ClientGate(registration));

            if (registration.Permissions.Keys.Any(identifier => !_providers.ContainsKey(identifier)))
            {
                throw new ArgumentException("A client permission refers to an unconfigured provider.", nameof(clients));
            }
        }

        _clients = registrations.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public AiServiceClientRegistration? FindClient(string? identifier) =>
        AiClientCredential.IsValidClientId(identifier) && _clients.TryGetValue(identifier!, out var gate)
            ? gate.Registration
            : null;

    /// <summary>Checks composition-time consistency without exposing configured account identifiers.</summary>
    public bool MatchesProviderBinding(string providerId, string? accountId) =>
        _providers.TryGetValue(providerId, out var gate) &&
        StringComparer.Ordinal.Equals(accountId, gate.Binding.AccountId);

    public ValueTask<IDisposable> AcquireCatalogAsync(
        AiServiceClientRegistration client,
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var gate = Authorize(client, providerId, streaming: false, accountId: null, cancellationToken);
        return AcquireAsync(client, gate, cancellationToken);
    }

    public ValueTask<IDisposable> AcquireStreamAsync(
        AiServiceClientRegistration client,
        AiRequest request,
        CancellationToken cancellationToken = default)
    {
        var gate = ValidateStream(client, request, cancellationToken);
        return AcquireAsync(client, gate, cancellationToken);
    }

    /// <summary>Validates an authenticated client's request without consuming an admission slot.</summary>
    /// <remarks>Dispatch must still acquire a lease. Do not use this as a substitute for admission.</remarks>
    public void AuthorizeStream(
        AiServiceClientRegistration client,
        AiRequest request,
        CancellationToken cancellationToken = default) =>
        _ = ValidateStream(client, request, cancellationToken);

    private ProviderGate ValidateStream(
        AiServiceClientRegistration client,
        AiRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (request.SessionId is not null)
        {
            // Remote session ownership is not established by this protocol. Accepting
            // arbitrary session identifiers could expose another client's conversation.
            throw new AiException(AiErrorCode.AuthorizationDenied, "Provider-managed session identifiers are not accepted by this service.");
        }

        return Authorize(client, request.ProviderId, streaming: true, request.AccountId, cancellationToken);
    }

    private ProviderGate Authorize(
        AiServiceClientRegistration client,
        string providerId,
        bool streaming,
        string? accountId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (client is null || !ReferenceEquals(FindClient(client.Credential.ClientId), client) ||
            string.IsNullOrWhiteSpace(providerId) ||
            !client.Permissions.TryGetValue(providerId, out var permission) ||
            !_providers.TryGetValue(providerId, out var gate) ||
            (streaming
                ? !permission.AllowStreaming || !StringComparer.Ordinal.Equals(accountId, gate.Binding.AccountId)
                : !permission.AllowModelDiscovery))
        {
            throw new AiException(AiErrorCode.AuthorizationDenied, "The client is not authorized for this operation.");
        }

        return gate;
    }

    private async ValueTask<IDisposable> AcquireAsync(
        AiServiceClientRegistration client,
        ProviderGate provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // This cap is checked before any provider wait, so one credential cannot
        // fill every provider queue. No separate unbounded client wait queue exists.
        var clientLease = _clients[client.Credential.ClientId].Acquire();
        try
        {
            var providerLease = await provider.AcquireAsync(cancellationToken).ConfigureAwait(false);
            return new CompositeLease(clientLease, providerLease);
        }
        catch
        {
            clientLease.Dispose();
            throw;
        }
    }

    private sealed class CompositeLease(IDisposable client, IDisposable provider) : IDisposable
    {
        private readonly IDisposable _client = client;
        private readonly IDisposable _provider = provider;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _provider.Dispose();
            }
            finally
            {
                _client.Dispose();
            }
        }
    }

    private sealed class ClientGate(AiServiceClientRegistration registration)
    {
        private int _outstanding;

        public AiServiceClientRegistration Registration { get; } = registration;

        public IDisposable Acquire()
        {
            while (true)
            {
                var current = Volatile.Read(ref _outstanding);
                if (current >= Registration.MaximumOutstandingOperations)
                {
                    throw new AiException(AiErrorCode.RateLimited, "The client operation limit is reached.");
                }

                if (Interlocked.CompareExchange(ref _outstanding, current + 1, current) == current)
                {
                    return new Lease(this);
                }
            }
        }

        private sealed class Lease(ClientGate owner) : IDisposable
        {
            private ClientGate? _owner = owner;

            public void Dispose()
            {
                var gate = Interlocked.Exchange(ref _owner, null);
                if (gate is not null) Interlocked.Decrement(ref gate._outstanding);
            }
        }
    }

    private sealed class ProviderGate(AiServiceProviderBinding binding)
    {
        private readonly SemaphoreSlim _slots = new(binding.MaximumConcurrentOperations, binding.MaximumConcurrentOperations);
        private readonly int _maximumAdmitted = binding.MaximumConcurrentOperations + binding.MaximumQueuedOperations;
        private int _admitted;

        public AiServiceProviderBinding Binding { get; } = binding;

        public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // CAS admission avoids unbounded waiter allocation and cannot transiently exceed the configured total.
            while (true)
            {
                var current = Volatile.Read(ref _admitted);
                if (current >= _maximumAdmitted)
                {
                    throw new AiException(AiErrorCode.RateLimited, "The provider operation queue is full.");
                }

                if (Interlocked.CompareExchange(ref _admitted, current + 1, current) == current)
                {
                    break;
                }
            }

            try
            {
                await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                // Honor cancellation even if it races an immediately available semaphore slot.
                if (cancellationToken.IsCancellationRequested)
                {
                    _slots.Release();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return new Lease(this);
            }
            catch
            {
                Interlocked.Decrement(ref _admitted);
                throw;
            }
        }

        private void Release()
        {
            _slots.Release();
            Interlocked.Decrement(ref _admitted);
        }

        private sealed class Lease(ProviderGate owner) : IDisposable
        {
            private ProviderGate? _owner = owner;
            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
        }
    }
}
