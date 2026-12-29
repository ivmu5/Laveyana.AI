# Laveyana.AI architecture

## Scope

Provider-neutral AI infrastructure for application clients. One shared runtime is used
in a local-service process or in an application process. Hosting mode and provider/model
selection are independent. Providers own their transport and credentials.

```mermaid
flowchart TD
  A[Applications] --> B[Client SDK]
  B --> C[Local IPC v2]
  B --> D[Embedded runtime]
  C --> E[Per-user host]
  E --> F[Authenticated principal and access policy]
  F --> G[Bounded provider admission]
  G --> H[Shared core runtime]
  D --> H
  H --> I[Account-bound provider instances]
```

| Module | Responsibility |
| --- | --- |
| Abstractions | Provider-independent request, model, event and error contracts |
| Core | Registry, account-bound instance adapters, request validation, stream orchestration |
| Client | Service discovery, host selection, safe embedded fallback |
| IPC | Bounded local frames, protocol negotiation, mutual credential proof |
| Security | Provisioned client identities, scoped provider grants, admission limits |
| Service | Persistent named-pipe listeners, authenticated IPC dispatch |
| Host | Per-user executable composition and installation lifecycle |
| Providers.ChatGPT | Official ChatGPT plan transport adapter and issued-client PKCE preparation |
| Android.Transport | Platform-neutral bounded Binder command dispatcher |
| Android.Client / Android.Host | Android explicit binding and package identity integration |
| Tasks | Desktop and Android durable session/task backend, owner-scoped records and priority worker |
| Content | Bounded owner-scoped attachment spool, typed rich runtime, embedded client and tool declaration policy |
| Android.App / Android.Diagnostic | Standalone host and opt-in device diagnostics |

Additional providers will be independently versioned. BrowserBridge is an independent optional
experimental integration and is not required by the public modules.

## Runtime invariants

- Each registered provider identifier names an independently configured instance. A provider adapter
  can expose multiple registrations of the same provider type, one for each account or environment.
- Account-bound requests must match the registered account exactly before model discovery and
  inference. Provider credentials remain in the host, never in the common request or IPC.
- Auto prefers a trusted, compatible service; embedded fallback is allowed only after affirmative
  absence of installation. An installed-but-stopped or unreachable host is unavailable, not absent.
  Access denial, incompatible protocol, invalid configuration and interrupted streams do not fall back.
- Keep host selection pinned through an operation. Multi-step workflows use
  `AiClientRouter.OpenConnectionAsync()` to pin one backend for file, rich and task calls.
  Never retry a dispatched operation implicitly.
- Text deltas are ordered and are followed by one validated terminal completion. Failure and
  cancellation never produce fabricated success.
- A normal request identifier is not a durable idempotency key. The durable task API issues
  its own session and task identifiers; submitted work is persisted before dispatch. A lost
  response is recovered via listing and event cursors, not by resubmission.
- Reserved capabilities (files, images, tools) are not implemented simply because a flag exists.

## Local-service trust

The Windows host runs in the current user's session, not as an elevated system service. The
installation manifest contains operational metadata, not client or provider secrets.
The IPC endpoint is local and per-user; it is not a remotely accessible listener.

Protocol v2 uses fresh nonces and role/domain-separated HMAC proofs to authenticate provisioned
client and host credentials during the connection handshake. The authenticated principal, not a
request field chosen by a client, determines provider grants. Catalog access and streaming are
authorized independently. The provider/account binding is checked before invoking the runtime,
and bounded admission prevents unbounded queue growth. Cancellation releases admission.

This is a local credential-based trust model. It does not establish OS package identity or protect
against an attacker controlling the same OS user, nor does the handshake alone establish
cryptographic integrity of subsequent frames. Secret files must be protected by the owning
OS user; provider OAuth tokens require a distinct secure store. Configuration replacement and
host restart form the initial revocation boundary. Remote transport will need its own authenticated
and encrypted channel and threat model.

Do not expose provider-managed session identifiers through the service until ownership and
creation are represented by explicit service APIs. Client-provided message history remains explicit in durable tasks; local session IDs group
operations with a fixed provider/model/account scope and are never forwarded as remote IDs.
A persisted owner binding is tied to the client credential generation. A different credential with
the same client name cannot inherit the prior owner's records. Running operations interrupted by
host shutdown or failure are not dispatched again.

For details of the desktop store and Binder transport see [durable tasks](durable-tasks.md)
and [Android integration](android.md).

## ChatGPT provider

The adapter uses authorized ChatGPT plan OAuth credentials with the supported Responses endpoint,
not a separate OpenAI API key. Live eligibility and interactive authorization remain gated; see
[authorization prerequisites](chatgpt-authorization.md). No client is granted the provider's raw
access or refresh token through the service.

## Roadmap

1. **R01**: provider-neutral contracts, registry, validation, stream orchestration, IPC and first
   transport adapter; automated Linux/Windows checks.
2. **R02**: per-user Windows-oriented host executable, installation, discovery and lifecycle,
   independent host processes and runtime verification.
3. **R03**: local application credential identity, provider/account scope, permission enforcement,
   bounded scheduling and isolated provider instances. Durable sessions and priority persistence
   are deferred to R06.
4. **R04**: eligible ChatGPT OAuth authorization, secure credential storage, refresh/revocation
   and explicitly authorized live-account smoke test.
5. **R05**: Android host/client adapter, Binder integration, background restrictions, large-file
   transfer and physical device validation.
6. **R06**: durable tasks, explicit session ownership, reattachment to known request states,
   priority policy, capability-specific content and tool permissions.
7. **R07**: additional providers in independent repositories and integration with LavForge.
8. **R08**: optional independent adapters and remote transport with explicit trust, authentication,
   authorization, and applicable provider eligibility checks.

Long-running and live tests are opt-in. Default CI runs deterministic build and contract checks
on Linux and Windows, including the neutral Android transport. Android workload compilation
runs manually or on dedicated `review/android-*` branches; device tests require physical or
emulated devices and are not implied by compilation.
