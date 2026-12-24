# Local AI host MVP

The host accepts an injected `IAiClient`; a consumer can inject the same `AiRuntime` that it would construct inside an embedded application. No provider implementation or sign-in credentials belong to the IPC layer.

## Boundaries

- The composable host runs a Windows local named-pipe endpoint under the interactive user's identity. Windows uses a first-instance check at host startup and both pipe endpoints request `CurrentUserOnly`. Other supported .NET desktop runtimes may be useful for IPC smoke testing.
- This is **user-level access only**, not application-level authentication or authorization. The current host is appropriate for trusted fixture providers; do not host sensitive accounts or expose private conversations to independent applications before per-application access control, verified service identity, and account scoping exist.
- The host negotiates protocol major version 1 for every connection. Requests, responses and each stream event use separately framed, bounded, length-prefixed UTF-8 payloads. One request per connection. There is no public network listener.
- The deployment supplies an authoritative `IAiInstallationProbe`. Pipe timeouts or unknown installation status do not prove absence. In Auto mode only a connection timeout plus explicitly confirmed non-installation permits in-process fallback. An operation dispatched to any backend is never retried automatically by the router.
- Service discovery currently makes a probe connection and the operation negotiates its own connection. A later protocol revision may add a negotiated lease or safely reuse connections.
- Listener instances are created once as a bounded pool and reused by disconnecting individual peers; the shared listening endpoint remains alive until host shutdown, even with one worker. After a successful terminal response, a bounded close grace allows the client to consume buffered response data before recycling the instance.
- Handshake, concurrent connection count, frame size and operation duration are bounded. Client disconnect cancels the running provider invocation cooperatively. A provider that ignores cancellation can still prevent timely shutdown.
- The MVP is an in-memory, request-scoped transport. Durable tasks, reattachment to previously dispatched tasks, multi-application permissions and credential storage are planned separately.
- A dedicated Windows host executable, startup/installation configuration, platform installation discovery and production identity verification are not implemented here.

## Android direction

Create an Android application host exposing an explicitly bound service over Binder/AIDL. Validate the caller UID and approved package signatures or user-granted pairing, exchange bounded protocol messages, and cancel operations when clients disconnect. The application-specific platform adapter should implement `IAiServiceDiscovery` and `IAiInstallationProbe` without changing the shared `IAiClient` contract. Android lifecycle, signature permissions and any foreground-service requirements must be verified with actual Android SDK/device tests before deployment.

## Smoke testing

With .NET SDK 10 installed:

```sh
dotnet run --project tests/Laveyana.AI.Host.Tests
```

The dependency-free executable checks router selection, no replay, frame limits, installation discovery, incompatible peers, remote failure isolation, disconnect cancellation and the complete named-pipe stream using separate child processes with fixture providers. It exercises both a multi-worker host and forty rapid probe/request cycles on a one-worker host, with no retry after readiness. Running these tests requires an available .NET SDK; source inspection alone is not evidence that they pass.
