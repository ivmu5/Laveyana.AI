# File transfer and rich content

The common text API is unchanged. The optional `IAiAttachmentClient` and
`IAiRichClient` features avoid silently downgrading files or tool calls to text.

## Transfer

Desktop and Binder clients expose `IAiAttachmentClient`. The host separately
grants files to authenticated registrations (desktop start/serve
`--attachment-clients ID1,ID2`, Android Host file transfer toggle).
Start upload with display name, media type, exact length and SHA-256. Send chunks
of at most 32 KiB at the returned exclusive offset. Recover a lost reply using
upload status or listing, never blindly resubmit. Completion checks length and
digest; read committed files by ID and cursor. Clients should independently
verify the downloaded digest. Delete when no longer needed.

The disk store reserves declared bytes before accepting uploads and applies
global/per-owner quotas (default 32 MiB/file, 64 MiB/owner, 256 MiB overall,
16 entries/owner). Files use random names in a dedicated protected directory
with exclusive writer lock. No client-supplied path, URL fetching or code
execution. MIME/name are metadata, not content validation. Owner-only OS
permissions are not encryption. A trusted app-private parent is required.

Files are temporary service-generation data, not durable task payloads. Stop,
restart or process death invalidates attachment IDs; startup cleans its own
stale spool files. Android uses private no-backup storage.

## Rich provider contract

`IAiRichProvider` advertises implemented rich capabilities. `AiProviderInstance`
preserves account binding and aliasing. `AiRichRuntime` uses the common provider
registry, admission policy and attachment store. Explicit text/image/file/tool
call/result parts carry IDs, not paths. Declared inputs are pinned and scoped to
the provider invocation. Output publication verifies size/digest; only newly
published handles can be emitted, and unexposed results are deleted. Output
capabilities must be requested explicitly.

Tool permission is deny-by-default per authenticated client/provider instance.
Definitions, names, bounded JSON, call IDs and historical result correlation
are checked. No tool is automatically executed: applications decide whether
to run an authorized separate operation and supply results explicitly.
JSON structure is checked, not full JSON Schema semantics.

## Rich inference over local transports

Desktop named-pipe protocol v2 and Binder support optional rich stream commands,
with legacy fields unchanged. The authenticated principal selects an owner-bound
runtime; the same provider/account authorization and admission limits apply.
Unexpected mixed frames, invalid rich event shapes and incomplete streams fail.
Desktop frames are capped at 1 MiB. Binder requests/replies are capped at 64 KiB
encoded, with Unicode-safe 8,192-character text delta chunks; an oversized atomic
tool event fails instead of being truncated. Large file bytes use the separate
attachment transfer API, not inference frames. Cancel or dispose a stream to stop
consumption and signal cooperative cancellation. Never automatically resubmit.

The desktop test-fixture provider copies a scoped input into a new owned output.
Android diagnostic fixture supports corresponding content and an explicitly
enabled diagnostic tool declaration. These fixtures never call a live provider.
An acknowledged output is still temporary and must be downloaded/verified before
service restart; listing allows recovery if the stream fails after publication.

Use `AiClientRouter.OpenConnectionAsync()` to select one backend for a workflow,
then `RequireRich()`, `RequireAttachments()` or `RequireTasks()` on that connection.
A service loss or missing provider capability does not switch backends. Embedded
composition can supply `AiEmbeddedClient` with the same account/admission and
content policy; it does not pretend to provide persistent service tasks.
The composition root retains ownership of the optional attachment store.

Tools remain caller-controlled data: receive a call, validate and authorize
the external operation outside the runtime, and explicitly supply its result
in a new rich request with the corresponding call history. There is no
automatic retry, invocation or continuation. Durable tasks still accept text
only; durable attachment lifetime and persisted rich/tool-result workflows
require a distinct future schema. ChatGPT transport remains text-only.
