# Laveyana.AI — development context

This is a provider-neutral .NET 10 infrastructure library for Laveyana applications.
The same runtime backs embedded clients and a per-user local-service host.
Read this file first; do not scan the whole repository when a task concerns one module.

## Architecture and ownership

| Task | Start with |
| --- | --- |
| Public request, model, event and error contracts | `src/Laveyana.AI.Abstractions` |
| Provider registration, account-bound aliases, validation, streaming | `src/Laveyana.AI.Core` |
| Host selection and installed-service discovery | `src/Laveyana.AI.Client` |
| Wire frames, handshake and transport | `src/Laveyana.AI.IPC` |
| Local host and access enforcement | `src/Laveyana.AI.Service` and `src/Laveyana.AI.Security` |
| Host executable and installation lifecycle | `src/Laveyana.AI.Host` |
| Android Binder host/client and transport | `src/Laveyana.AI.Android.*` and `docs/android.md` |
| Standalone Android app and device diagnostics | `src/Laveyana.AI.Android.App`, `src/Laveyana.AI.Android.Diagnostic`, `docs/android-app.md` |
| Files and rich provider/tool policy | `src/Laveyana.AI.Content`, attachment/rich DTOs in Abstractions, `docs/content.md` |
| Durable local task backend, explicit session ownership | `src/Laveyana.AI.Tasks`, task DTOs in Abstractions, `docs/durable-tasks.md` |
| Official ChatGPT plan transport | `src/Laveyana.AI.Providers.ChatGPT` |
| Cross-module design and next stages | `docs/architecture.md` and `docs/development-context.md` |

Core depends on abstractions, not concrete providers, UI, IPC or platform code.
Provider instances may have distinct registered identifiers for different accounts.
The service does not trust a client-supplied identity: authorization starts with an authenticated
connection principal. Account binding and provider grants must be checked before dispatch.
Auto mode can use embedded operation only on confirmed service absence, never on access
denial, timeout, invalid configuration, protocol mismatch or an interrupted operation.
Do not replay dispatched operations automatically.

## Workflow

- Work in batches of two or three compatible roadmap stages. Reuse this checkpoint and
  examine only affected modules and their contract/test dependencies.
- Use only the number of agents justified by genuinely independent work. One owner per file
  group; coordinate interface changes before implementation.
- Use English source names, comments, public documentation and commit messages.
- Keep the existing noncommercial Laveyana license. Optional experimental adapters remain
  separate; no public component depends on BrowserBridge implementation.
- Use `bash scripts/check.sh` or `./scripts/check.ps1`. Default CI runs fast deterministic
  checks on Linux and Windows; live/long-running checks require explicit execution. Android
  workload compilation is manual or restricted to explicit `review/android-*` branches.
- Submit changes through a PR. Merge only the exact reviewed head after required CI succeeds.
  Never publish releases or enable live credentials without approval.
- Update the short development checkpoint after each batch; state what is compiled/tested,
  what is not, remaining blockers, and the next narrow set of files to inspect.
