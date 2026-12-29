# Development checkpoint

## Verified baseline

R01–R03 were compiled and verified on Ubuntu and Windows. The reviewed R02–R03
master revision was `42d96a3d3d8964d3e533892f4c8fc9037c82dad7` with
[49 deterministic scenario groups passing](https://github.com/ivmu5/Laveyana.AI/actions/runs/51746290630).
See `AGENTS.md` for the module map; do not reread unrelated providers.

## R04–R06 implementation batch

The reviewed code revision `581b60f27e4771c7f6beeb24530a6370cbf5b45f` passed
[64 groups on Windows/Linux](https://github.com/ivmu5/Laveyana.AI/actions/runs/52397713160)
and [both Android adapter builds](https://github.com/ivmu5/Laveyana.AI/actions/runs/52397713161),
with zero build warnings or errors. No device or live account test was performed.

- R04: prepared issued-client PKCE/callback/code-exchange construction and negative tests.
  Eligibility for the official registration path is still unconfirmed; no interactive consent,
  ID-token validation, secure OAuth refresh/revocation store or live account test is claimed.
  See `docs/chatgpt-authorization.md`.
- R05: added neutral Android transport and Android-specific explicit Binder binding/host
  libraries with signature and UID policy, bounded operation dispatch and cancellation.
  Android workload compilation is separated from quick CI; app packaging, foreground
  lifecycle, large objects and device validation remain outstanding. See `docs/android.md`.
- R06: added owner-bound durable task/session store, bounded prioritized worker, cursor
  paging, cancellation and conservative restart recovery. Desktop IPC implements
  `IAiTaskClient` on the existing authenticated data plane; the real host enables its task store
  inside the installation directory. The operation has no provider-side session ID.
  The tests cover recovery after process crash and reconnection after host restart.
  Android durable endpoints, attachments/images/tools and provider-specific content remain
  outstanding. See `docs/durable-tasks.md`.

The exact reviewed GitHub head and associated quick CI run are authoritative for
compilation and deterministic results. Android compilation and device/lifecycle validation
must be tracked separately. No release or live provider account has been enabled.

## R05/R06 continuation

- R05: standalone Android host and diagnostic APK projects, explicit user-started
  foreground controller with visible notification/stop, app-private provisioning and
  signed-package grants. Device script and diagnostics cover discovery/identity,
  cancellation, process death, durable reattachment and file transfer. Device
  verification remains separate. See `docs/android-app.md`.
- R06: shared durable wire validation, Android private no-backup task store and
  stale Binder generation invalidation, bounded Unicode deltas and adaptive replay.
- R06 content: owner-bound, SHA-256-verified bounded chunk transfers on desktop and
  Binder; separately granted file access. Added rich in-process provider runtime
  with scoped input/output file handles and deny-by-default tool declarations.
  Remote rich inference and linking files/tools to durable operations are outstanding.
  Temporary files expire on service generation change; see `docs/content.md`.
- R04 remains gated; ChatGPT transport is text-only.

## Rich transport and client workflow continuation

- R06: rich streaming for the authenticated named-pipe and Binder data planes, with shared
  strict event validation and Unicode-safe Binder text segmentation. The standalone
  host composes the owner-bound runtime and explicit tool/attachment policy.
- R06/R07: client workflow selection pins the backend for related calls; embedded
  composition supports rich content with the same policy and does not emulate
  persistent service tasks. Text-only legacy APIs and confirmed-absence fallback
  are unchanged. See `docs/content.md`.
- Quick CI includes desktop rich IPC, neutral Android rich dispatcher, embedded
  workflow and real desktop host rich attachment checks; Android workload CI
  compiles adapter and APK projects. The exact reviewed head must pass CI before
  merge. Device tests and real account checks remain unperformed.

## Next compatible work

1. Verify signed host/diagnostic APKs on Android devices, including process death
   and foreground lifecycle; design durable attachment lifetime and persisted rich
   tool-result workflows (current durable schema remains text-only). Inspect only Android, Content, Tasks and affected contracts.
2. R07: independent provider repositories and LavForge integration. Separate provider packages
   only after a stable verified abstractions version is available. Preserve the current license.
3. R08: remote transport and optional independent adapters. Remote security needs an explicit
   authentication/encryption design; do not reuse a local credential protocol as remote trust.
4. Resume the remaining R04 authorization steps only upon confirmation of the official
   registration path. Do not equate transport fixtures with live plan access.

## Fast continuation

Confirm current master and open PRs; read `AGENTS.md` and this checkpoint, then
only affected contracts and tests. Coordinate interface changes, build/test through
quick CI, audit and merge the exact successful head. Android workload compilation is
opt-in; no live tests or releases without approval. Update this checkpoint after each batch.
