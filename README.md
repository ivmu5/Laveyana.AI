# Laveyana.AI

Provider-neutral AI infrastructure for Laveyana applications and independent clients.

This R01 development snapshot introduces one shared runtime, with embedded and local-service hosting through a common client contract. Provider integrations remain optional.

## Build and contract checks

Requires the .NET 10 SDK. The initial solution has no third-party package dependencies.

```sh
bash scripts/check.sh
```

On Windows:

```powershell
.\scripts\check.ps1
```

These commands build the integration solution and run each dependency-free console test harness. They must be executed in a .NET 10 environment before treating the snapshot as verified. No actual user credentials are needed in the deterministic checks.

## Status and scope

- Core: explicit provider/model selection, a validated text request, capability checks, cancellation and ordered stream events.
- Client: service-only, embedded-only and automatic selection. Only a confirmed absence of the installed service permits fallback in Auto mode.
- Local IPC: versioned, bounded, per-user named-pipe transport prototype. Application-granular authentication, account permissions and installed host discovery are later milestones.
- ChatGPT: documented Responses transport using authorized ChatGPT plan OAuth credentials. This is a transport adapter, not a completed OAuth login or evidence of live service access.
- Android: common abstractions only; production Android host, Binder integration, device validation and platform lifecycle are future work.
- All additional AI providers are optional and independently versioned. The integration workspace temporarily includes the ChatGPT provider to validate the initial contracts before extracting independent repositories.
- BrowserBridge is an independent optional experimental integration. Its implementation is not part of this solution.

See [the architecture and roadmap](docs/architecture.md) for design boundaries, constraints and next phases.

## License

Laveyana.AI Noncommercial Source License 1.0, adapted from the LavPulse license with project-specific references. See [LICENSE](LICENSE).
