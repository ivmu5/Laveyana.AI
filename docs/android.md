# Android bound-service transport (R05)

The existing `IAiClient`/`AiClientRouter` remain the application-facing contract. The Android transport uses Binder, not a local TCP server or the desktop named-pipe protocol. The new projects are:

- `Laveyana.AI.Android.Transport`: platform-neutral bounded request/reply protocol, signer pinning and owner-scoped operation dispatcher.
- `Laveyana.AI.Android.Client`: .NET for Android discovery and Binder-backed `IAiClient` and optional `IAiTaskClient` implementation.
- `Laveyana.AI.Android.Host`: .NET for Android reusable bound service base class. The concrete host application must supply its runtime, account/provider policy, per-client registrations and signer pins. It is not a standalone installed APK.

## Host application packaging

Target Android API 28 or later. A concrete host app subclasses `AndroidAiService`, implements `CreateRuntime`, `CreateAccessControl` and `GetClientGrants`, and declares the service explicitly. For example, with a matching Java component name assigned through `[Service(Name = "com.laveyana.ai.AiHostService", Exported = true, Permission = "com.laveyana.ai.permission.BIND_AI")]` on the concrete class, merge these manifest elements:

```xml
<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <permission android:name="com.laveyana.ai.permission.BIND_AI"
              android:protectionLevel="signature" />
  <queries>
    <package android:name="com.laveyana.forge" />
    <!-- Include every allowed client package. -->
  </queries>
</manifest>
```

The host sees the OS-assigned calling UID on every Binder transaction, resolves exactly one package for that UID, rejects shared-UID packages, checks the installed APK's single current signing certificate against a SHA-256 pin, and selects the corresponding immutable service registration. Client-supplied identity strings and remote session IDs are not accepted as authentication. The signature permission is a further binding boundary; the current package/pin and provider/account grants are checked per operation even if a Binder reference was passed to another process. Configure exact signing certificates for the deployed application builds, not a debug signing key in production. A signing-key rotation requires updating the trusted pins. A compromised trusted app, root, or host process is outside this boundary.

The existing `AiServiceClientRegistration` includes an internal `AiClientCredential`; provide a unique generated secret/identifier for every registration. For Android these credentials are only used by the shared access-control model, not transmitted or distributed to client apps. The client identity is established by Android package/UID/pin checks. Model and streaming grants, account binding and provider concurrency limits use the same enforcement as the desktop host. Host-owned credentials and provider secrets never reach app clients.

## Client app packaging and use

```xml
<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <uses-permission android:name="com.laveyana.ai.permission.BIND_AI" />
  <queries>
    <package android:name="com.laveyana.ai" />
  </queries>
</manifest>
```

Add the Android client project reference and configure discovery with the installed host package, exact service component and the host's current certificate fingerprint:

```csharp
var discovery = new AndroidAiServiceDiscovery(context,
    new AndroidAiServiceOptions("com.laveyana.ai", "com.laveyana.ai.AiHostService",
        new AndroidSignerPin(hostCertificateSha256Hex), PackageVisibilityGuaranteed: true));
IAiClient client = new AiClientRouter(AiClientMode.Auto, discovery, createEmbedded);
```

Only enable `PackageVisibilityGuaranteed` after checking the merged manifest for the exact package query (or an independently guaranteed package visibility mechanism). Android can hide installed packages without such visibility; the conservative default maps a `NameNotFoundException` to `Unavailable`, not `NotInstalled`. An incorrect pin maps to `AccessDenied`; an installed but disabled/null-binding host is `Unavailable`; a missing component in a known package or an incompatible protocol maps to `Incompatible`. Binding failures, timeouts, permission failures and process death must never trigger embedded fallback. Probe and dispatch are separate bindings, and the actual invocation checks the configured identity again. No interrupted/dispatched operation is replayed automatically.

## Operation lifetime and resource limits

Each invocation binds using the application context, starts a single catalog/stream operation and polls its operation ID. The host never waits for a provider inside the Binder transaction. Each poll yields a single queued event, model catalog, pending state, or terminal response. The transaction payload is at most 64 KiB; the parcel also has an explicit size limit. Each operation has a four-response bounded queue with backpressure. The host applies global and per-client operation caps, as well as existing per-provider admission limits. Admission remains reserved while an uncooperative provider is still executing, even after cancellation. A model catalog or event too large for this protocol fails explicitly; a future contract may use file descriptors or chunked large objects.

Cancellation or enumeration disposal sends a best-effort cancellation transaction. The per-operation client Binder death recipient cancels provider work when the client process dies; a 30-second inactivity timer also bounds abandoned operations and a ten-minute operation lifetime bounds requests even with active polling. Provider cancellation remains cooperative. The service cancels work on `OnDestroy`. The bound-service base does not keep a process alive by itself: Android can destroy an idle or background process. For explicitly activated/foreground hosts, override `StartTransportOnCreate` to false, call `StartTransport()` after the host's activation policy approves it, and await `StopTransportAsync()` before restarting. Stop invalidates stale Binder generations immediately and requests cooperative cancellation; an uncooperative provider delays restart. Connected clients must release stale bindings and reconnect. An installed disabled service remains unavailable.

The optional durable task coordinator is enabled by overriding `EnableDurableTasks` and providing stable, securely persisted registrations for unchanged package/signer pins. It uses the host's app-private no-backup directory. Durable calls have no client death token: task submission persists before returning its ID, and the task remains independent of that client process. On host restart, interrupted provider work is never replayed; only queued tasks are eligible to resume after authorization. Read sessions/tasks and event cursors to recover instead of automatically submitting again. For byte bounds, app-private storage and ownership semantics, see [durable tasks](durable-tasks.md). A foreground service policy is still required to improve background execution continuity; no service can guarantee that Android keeps its process alive.

## Verification

The neutral protocol, dispatcher and pin tests run with the normal fast .NET checks. Android-specific projects are separate from the SDK-only solution so normal Linux/Windows checks do not install mobile workloads. To compile them from a machine with .NET 10 for Android and an appropriate JDK/Android SDK:

```sh
dotnet workload install android
dotnet build src/Laveyana.AI.Android.Client/Laveyana.AI.Android.Client.csproj -c Release
dotnet build src/Laveyana.AI.Android.Host/Laveyana.AI.Android.Host.csproj -c Release
```

The Binder and package-manager method signatures were checked against Microsoft .NET Android API documentation. This does not substitute for an Android workload build or device instrumentation. Required device tests with separate signed APKs: installed/absent/hidden/wrong-signer detection; allowed and denied package/permission; catalog and streaming; cancellation and early consumer disposal; client process death; host process death and restart; concurrent clients; workload limits; durable task submission and recovery after client/host process death; app-private store permissions; stale Binder handles after explicit stop; background/idle service lifecycle. These device tests and standalone host packaging are outstanding until explicitly verified.
