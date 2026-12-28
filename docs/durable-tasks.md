# Durable task coordinator (R06)

`Laveyana.AI.Tasks` provides a local service-side task coordinator with a shared set of
wire-ready DTOs in `Laveyana.AI.Abstractions`. It accepts an existing `IAiClient` runtime and
`AiServiceAccessControl`. It does not own provider credentials or implement provider-specific
sessions. The transport must authenticate callers before passing their actual
`AiServiceClientRegistration` to any coordinator operation.

## Session and task semantics

- A session is an opaque service-created ID, scoped to one registered provider instance, model
  and account. It groups independent operations; it is not a provider conversation identifier.
- Each submission includes the application's full text message context. The coordinator
  generates both a fresh task ID and an independent provider-facing invocation ID. Remote
  `AiRequest.SessionId` is always null; no arbitrary provider conversation can be attached.
- A submission persists a queued record before acknowledging it. One worker dispatches
  queued tasks by priority (high, normal, low), then FIFO within each priority. There is no
  preemption of an executing task. The normal provider/client admission lease is acquired
  before inference. Continuous high-priority work can delay low-priority work.
- The worker persists Running before calling any provider mechanism. On restart, previously
  running or cancellation-requested tasks become Interrupted, with previously committed text
  events available. They are never automatically invoked again. Queued work has not started
  and can safely resume on restart after rechecking the original owner's current registration,
  provider grant and account.
- Cancellation of a queued task is terminal and prevents dispatch. Cancellation of a running
  task persists CancellationRequested, signals cooperative cancellation and changes to
  Cancelled once the execution exits. Provider cancellation is not a guarantee of rolling
  back a remote action. Host shutdown interrupts active work and leaves queued work pending.
- Success is persisted together with the validated terminal completion event. Failures contain
  only a stable domain error code, not exception messages or provider secrets.
- Read session/task lists to discover retained IDs if a submission acknowledgment was lost.
  Read task events after the exclusive one-based cursor (zero initially), up to 256 per call.
  Use the returned snapshot to distinguish completion, failure, cancellation, interruption
  and unfinished work. Polling does not dispatch inference again.

## Ownership and persistence

The live authenticated registration must match the security registry. Persisted records bind
to the credential generation using a domain-separated ownership identifier as well as the
client ID. Re-provisioning a different credential under an existing client ID does not expose
old records. Current grants and account scope are checked before lookup, submission, polling,
cancellation and deletion. Revoked records remain private and occupy retained storage until
the host administrator performs offline retention maintenance or restores authorization.
The central OS user and administrators remain within the existing local trust boundary.

The coordinator uses a dedicated owner-only directory on Windows/Linux/macOS/Android and an exclusive
writer lock; deploy it under an already trusted per-user application data parent, not a shared
writable path. The file adapter uses protected, atomic replacement of bounded JSON records
and flushes file contents before renaming. Process-crash recovery is tested separately; this
is not a database with transactional filesystem guarantees against machine power loss.
Owner-only filesystem protection is not encryption at rest. The directory can contain
sensitive prompts and model responses and must not be copied to untrusted storage.

Each mutation replaces only the affected task record. This intentionally simple bounded
snapshot approach rewrites earlier deltas on later commits; it is not optimized for sustained
high-volume streaming. A future append journal or transactional storage adapter can reduce
write amplification. There is no long-term automatic retention policy: the caller deletes
terminal tasks, then their empty sessions. Global and per-owner retained-session/task quotas,
outstanding work quotas, message count, event count and input/output character limits bound
storage, scheduling and replay. Private task storage is released only after the worker stops.
Providers must cooperate with cancellation for timely shutdown.

## Verification scope

The deterministic task suite covers account and credential isolation, priority order,
event pagination, queued and active cancellation, retained data and credential replacement
after restart, an actual child process kill during a persisted invocation, revoked queued work,
output limits, malformed provider completion, admission and retention, storage permissions
and exclusive writer ownership. The Android-neutral transport tests also cover bounded replay,
credential ownership, death-token independence and generation shutdown. Actual Android filesystem,
Binder and lifecycle behavior still require workload and signed-device validation.

This stage implements text tasks and service-owned session scopes. Provider-managed conversation
state, multimodal attachment/file transfer, executable tool calls and tool authorization are
not implemented by the text contract. Do not equate durable polling with automatic continuation
of an interrupted remote inference.

## Desktop service client

The installed host enables its store in the installation directory's `tasks` child.
Use the authenticated installed-service discovery and request the optional
`IAiTaskClient` feature from its returned client, rather than routing a durable task
to an embedded backend:

```csharp
var discovery = new InstalledAiServiceDiscovery(manifestStore, credential);
var result = await discovery.DiscoverAsync(cancellationToken);
if (result.Status != AiServiceStatus.Available || result.Client is not IAiTaskClient tasks)
    throw new InvalidOperationException("The durable service is unavailable.");

var session = await tasks.CreateSessionAsync(providerId, modelId, accountId, cancellationToken);
var task = await tasks.SubmitAsync(session.Id, messages, cancellationToken: cancellationToken);
var page = await tasks.ReadEventsAsync(task.Id, afterSequence: 0, cancellationToken: cancellationToken);
// Preserve task.Id and page.NextCursor. Reconnect and poll without resubmitting.
```

Recover ambiguous create/submit responses by listing sessions and tasks; do not retry
submissions automatically. If connected to an older host, the optional operation can
fail as unsupported or invalid rather than triggering embedded execution. Uninstall
removes the installation registration, not retained task data. Delete tasks/sessions
explicitly while authorized, or manage their protected directory offline while stopped.


## Android service client

The Android bound-service base can opt in with `EnableDurableTasks` and creates its store
under the host application's private `NoBackupFilesDir/ai-tasks`. The app must keep credentials
stable for each unchanged registered package/signing pin; re-provisioning changes ownership.
Use the same `IAiTaskClient` contract on the client returned by `AndroidAiServiceDiscovery`.
The Binder protocol shares command/result validation with the desktop transport and does not
use a death token for durable commands. Losing a client process or binding does not cancel
a committed task. Keeping the host process alive is a separate Android service lifecycle
policy; after a host process restart, queued work is rechecked while Running and
CancellationRequested become Interrupted.

Binder requests and responses are limited to 64 KiB of serialized JSON. Android hosts
cap each persisted event at 8192 UTF-16 code units, splitting larger provider text deltas
at Unicode boundaries without changing concatenated text. An event replay page may contain
fewer events than requested to fit the byte budget; use NextCursor and HasMore rather than
assuming the requested page size. Session and task lists are bounded to 8 retained sessions
and 128 retained tasks per owner, respectively. Larger input payloads are rejected before
dispatch. File descriptor and attachment transfer use separate future contracts.

Explicit service activation/deactivation invalidates old Binder references before awaiting
cooperative dispatcher and durable worker shutdown. A stopped service is unavailable, not
an affirmative absence of installation. A provider that disregards cancellation can delay
the next activation. Clients must release stale bindings before reconnecting.
