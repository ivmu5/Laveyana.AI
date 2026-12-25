# Development checkpoint

## Baseline

R01 was compiled and verified on Ubuntu and Windows in
[Quick checks run 3](https://github.com/ivmu5/Laveyana.AI/actions/runs/51678475937).
Its verified master revision was `37089222759cf787d86a8be4209e58dfafa1786c`.
The original cross-process listener race was fixed with a persistent pool and a repeated
single-listener reconnect regression.

## Current batch: R02–R03

The batch introduces the per-user platform host and installation/discovery lifecycle,
protocol-v2 local credentials, access policy, provider/account binding and bounded admission.
A distinct provider instance identifier permits two independently configured accounts of the
same provider type without hard-coding account routing into individual applications.

The batch must pass the Linux and Windows CI checks at its reviewed head before merge.
The SDK scripts are the canonical fast checks. See `AGENTS.md` before starting more work.
Do not re-read unrelated provider code for host or core changes.

## Remaining work

- R04: confirm the permitted official ChatGPT plan registration path for the current license.
  Interactive consent, identity validation, credentials, refresh/revocation and real account
  tests have not been completed. Read only `docs/chatgpt-authorization.md` and the ChatGPT
  provider contract when resuming this stage.
- R05: Android Binder host/client implementation and lifecycle; read Abstractions, Client,
  Security and platform host contracts, but do not replicate the Windows IPC implementation.
- R06: explicit session ownership, durable task state, prioritized queueing, resumption and
  richer provider content; do not infer stateful remote sessions from a request identifier.
- R07: independent provider repositories and LavForge integration. Separate provider packages
  only after a stable verified abstractions version is available.
- R08: remote transport and optional independent adapters.

## Fast continuation

1. Confirm current master and open PRs.
2. Read this checkpoint and the module map in `AGENTS.md`.
3. Inspect only the files of the next two or three compatible stages and their tests.
4. Coordinate external contract changes first; avoid general source scans.
5. Run quick CI, audit changed code, and merge the exact successful head.
6. Update this checkpoint with results and outstanding blockers. Do not publish a release.
