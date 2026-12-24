# Laveyana.AI architecture — R01 foundation

Status: initial prototype, not a production security boundary or published API contract.

## Intent

The same provider-independent runtime is hosted in-process or by a separate local host.
Applications reference the abstractions and client SDK rather than a concrete provider.
Provider implementations may be built and versioned independently. No provider is a mandatory core dependency.

```mermaid
flowchart TD
  A[Applications] --> B[Client SDK]
  B --> C[Service host via local IPC]
  B --> D[Embedded host]
  C --> E[Shared runtime]
  D --> F[Same runtime in-process]
  E --> G[Registered providers]
  F --> G
```

## Boundaries

| Module | Responsibility |
| --- | --- |
| Abstractions | Stable, provider-agnostic contracts and event/error vocabulary |
| Core | Registry, request validation, model capability validation, stream orchestration |
| Client | Select and pin the hosting mode for each operation |
| IPC | Bounded local messages, version negotiation and distinct connection errors |
| Service | Host the same client/runtime over local IPC |
| Providers.ChatGPT | Official ChatGPT plan OAuth-backed transport adapter; independent implementation |

The BrowserBridge project remains independent and private. A future optional adapter can use
the same public provider contract; no source, credentials, or implementation is required
by any public module.

## R01 decisions

- Hosting mode and provider/model selection are two orthogonal decisions.
- Auto mode prefers a trusted, compatible service. Embedded fallback is legal only before
  dispatch and after an affirmative not-installed result. Timeout, unknown availability,
  access denied, protocol mismatch, server errors and interrupted streams are not fallback signals.
- Connections are pinned through an operation; an interrupted stream is not automatically replayed.
- Explicitly advertise only supported capabilities. A reserved flag is not an implemented feature.
- Stream events are ordered text deltas followed by one completion event. Failures are typed, not fabricated completions.
- A request ID identifies an operation; it is not by itself a cross-provider idempotency guarantee.
- R01 uses an explicit provider-scoped account. Account-aware discovery, sessions, permissions,
  queueing and durable request state require a later version of the contracts.
- No production credentials are included in source, test fixtures or IPC samples.
- Windows local transport is per-user. A user ACL is not per-application authentication.
  Do not expose production accounts across clients until application authentication, authorization,
  data isolation and revocation are implemented and reviewed.
- Android service/Binder integration will have a platform-specific adapter under the same client contract.
  Background execution and install discovery must be tested on a device with the supported SDK.

## Provider eligibility and authorization

The ChatGPT adapter uses authorized OAuth plan credentials with the supported Responses endpoint,
not a separate API key. The endpoint's host name does not determine the billing/account path.

Sign in with ChatGPT developer documentation:
- https://developers.openai.com/siwc/quickstart
- https://developers.openai.com/siwc/token-sharing-open-source
- https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference

The noncommercial source-available project license is not automatically evidence of eligibility
for the OSS client registration flow. Confirm official availability/client access before implementing
full user authorization or enabling live requests. The transport takes an authorized credential source;
it is not a completed sign-in implementation.

## Roadmap

1. **R01**: provider contract, registry, validation, streaming, host selection, IPC prototype, authorized
   transport adapter, deterministic test harnesses.
2. **R02**: compile and runtime verification on .NET 10; Windows host executable and installed-service
   discovery; cross-process tests, reconnect and version compatibility.
3. **R03**: application identity and ACLs, isolated account storage, session ownership,
   scheduler and per-account rate/concurrency control.
4. **R04**: eligible ChatGPT authorization, account-aware model catalog, tested consent, credential
   refresh/revocation, end-to-end live request with user approval.
5. **R05**: Android service/client adapter, background restrictions, large-file streaming and device tests.
6. **R06**: durable tasks, reattachment to known request states, tool permissions, capability-specific content.
7. **R07**: additional providers in independent repositories and integration with LavForge.
8. **R08**: optional independently maintained adapters and remote transport with explicit trust, authentication,
   authorization, and applicable provider eligibility checks.

Long-running and live tests are opt-in. The default CI runs only deterministic build and contract checks.
