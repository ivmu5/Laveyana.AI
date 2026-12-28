# Laveyana.AI

Provider-neutral AI infrastructure for Laveyana applications and independent clients.

One shared runtime supports in-process embedding or a separate, per-user service host.
Providers remain optional, independently configured components. Account-bound registration
identifiers allow multiple instances of the same provider type.

## Build and contract checks

Requires the .NET 10 SDK. The integration solution has no third-party package dependencies.

```sh
bash scripts/check.sh
```

On Windows:

```powershell
./scripts/check.ps1
```

Both commands build the solution and execute the deterministic console test harnesses.
The default CI verifies Windows and Linux; it does not contact external AI accounts.

## Local host and client

The standalone host supports installation metadata, provisioning local application credentials,
start/serve/status/stop, revocation and uninstall. Applications can use the installation-aware
discovery API with their provisioned credential, then use the same common client API as the
embedded runtime. An absent installation permits embedded fallback; a denied or unavailable
installed service does not.

Run the host executable with `--help` for current commands. The default CLI registers no live
provider; independent provider composition is exposed through `AiHostRuntime`.
The explicit test fixture is for development checks only.

Protocol v2 requires mutual credential proof before dispatch. Provider and account grants,
bounded per-client admission and per-provider concurrency/queue limits are enforced on the
service side. This per-user local trust model is not isolation from hostile processes under
the same OS identity.

## Status and scope

- Core: validated text streams, capabilities, cancellation, account-bound provider aliases.
- Host: Windows-oriented per-user lifecycle and installation-aware IPC; Linux is covered by
  deterministic cross-process checks.
- ChatGPT: documented Responses transport using authorized ChatGPT plan OAuth credentials,
  with issued-client PKCE/callback preparation, not a completed OAuth login or evidence of live service access.
- Android: Binder host/client integration libraries and bounded transport; requires an Android
  app to declare and compose the service, signature permission and package trust configuration.
  Device and background lifecycle verification remain separate; see [Android integration](docs/android.md).
- Durable tasks: registered client-owned sessions, persistent operations, priority scheduling,
  cancellation and cursor-based event reattachment through the desktop host. Obtain
  `IAiTaskClient` from the discovered service client; never fall back to embedded mode for durable
  operations. See [durable tasks](docs/durable-tasks.md). Android durable transport, attachments
  and tools are not yet implemented.
- BrowserBridge is an independent optional experimental integration. Its implementation is not
  part of this solution.

See [architecture and roadmap](docs/architecture.md), the [development checkpoint](docs/development-context.md),
and [ChatGPT authorization prerequisites](docs/chatgpt-authorization.md).

## License

Laveyana.AI Noncommercial Source License 1.0, adapted from the LavPulse license with
project-specific references. See [LICENSE](LICENSE).
