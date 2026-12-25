# Laveyana.AI.Security

Local service credential registry, operation permissions and bounded admission. This is a dependency-free service-side policy layer, not a platform keystore or online identity provider.

## Trust and authentication

- Each authorized application is provisioned an independent, cryptographically generated 32-byte shared secret with an ordinal ASCII identity (1–128 characters: letters, digits, dot, underscore or hyphen). Duplicate identities and duplicate secrets are rejected. The provisioning owner must distribute keys through a protected local mechanism and never store them in source control, traces, IPC messages or command-line arguments.
- Named Pipes protocol v2 authenticates each new connection with a client nonce, a fresh server nonce, a server HMAC-SHA256 proof and a separate client HMAC-SHA256 proof. Proofs bind the version/domain, role, identity and both nonces. The client verifies the service's proof before revealing its own proof. Comparisons are constant-time and captured proofs cannot authorize a different challenge. Protocol v1 is not accepted.
- The principal for an operation is the registered credential established by that connection, not data in a generation request. Missing/unknown/invalid credentials fail closed. Only an authoritative non-installation result combined with a local connection timeout may trigger embedded selection; authentication denial or protocol incompatibility never does.
- This authenticates possession of a provisioned application credential over a current-user-only local pipe. It does **not** attest process identity, package signature or OS sandbox isolation. Code running as the same Windows account with access to the shared secret can impersonate that client; malicious same-user process compromise, pipe relaying and per-frame cryptographic integrity are outside this threat model. Do not expose this protocol over a remote pipe or network transport.
- The host owns credential persistence and secure provisioning. The credential object copies its key, has no secret-bearing public property, rejects direct JSON serialization and deserialization, and is intended to live only for its configured host/client lifetime. Configuration is immutable while a host runs. Rotate or revoke credentials by replacing the protected configuration and restarting the host; active invocations are cancelled on shutdown cooperatively.

## Authorization and admission

The service explicitly binds each registered provider alias to one configured account (or a null account for a local environment). Providers and grants are deny-by-default:

- A credential receives only explicitly allowed provider aliases, independently for catalog and streaming operations.
- A streaming request's account identifier must exactly match the alias binding, including null. The host must register the same account-scoped instance in its runtime and policy. Multiple accounts use distinct aliases; no account can be selected by arbitrary request parameters.
- Provider-hosted session IDs are rejected by the centralized service until service-owned session creation and ownership can be established. There is no durable conversation restoration, cross-app task access or session authorization in this revision.
- Active operations are bounded by the provider's concurrency limit and total admitted operations by concurrency plus queue capacity. A second independent limit bounds active plus queued operations per client across all providers (default four). A full queue or client limit returns a typed rate-limit error immediately, not an unbounded wait.
- A granted lease is held for the complete runtime operation and response, and released when the operation completes, errors or cancels. Waiting operations observe cancellation and release their admissions. Client admissions cannot consume another provider's concurrency directly. The host has a separate bound on the number of pipe connections.
- This is bounded in-memory scheduling, not a durable job queue; it does not promise strict FIFO, priority fairness or provider subscription quota accounting.

Tests in `tests/Laveyana.AI.Host.Tests` cover authentication, denial, account/session boundaries, proof replay/reflection, malformed frames, duplicate secret rejection, admission overflow, cancellation and cross-process listener reuse.
