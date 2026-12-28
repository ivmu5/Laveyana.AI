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

The rich runtime is an in-process component verified using a fixture rich
provider. Remote rich streaming and durable attachment/tool task payloads
remain unimplemented. ChatGPT transport remains text-only and no real
account is contacted by these tests.
