# R01 verification record

## Scope and team review

The initial implementation was split across three workers: abstractions/core, hosting/client/IPC,
and the ChatGPT transport. The architecture and shared request/event/error contract were coordinated
centrally, then an independent cross-module static review was performed.

Review changes included:

- Enforcing text-delta and terminal-event payload invariants at both IPC boundaries.
- Matching embedded and service validation errors on invalid input.
- Rejecting malformed ChatGPT completion events and preserving text refusal deltas.
- Prioritizing caller cancellation when transport failure and cancellation occur concurrently.
- Distinguishing affirmative absence of installation from transport unavailability, denial and incompatibility.
- Preventing in-flight replay or fallback after request dispatch.
- Clarifying explicit account scope, fresh catalog discovery and absence of cross-invocation idempotency.

## Prepared deterministic checks

| Harness | Scenario groups |
| --- | ---: |
| Core | 15 |
| Hosting and IPC, including a separate-process smoke scenario | 8 |
| ChatGPT transport with fake HTTP | 15 |
| Total | 38 |

These are prepared tests, not passing-test results.

## Initial local verification

- Inspected inter-module public contracts and selected implementation paths.
- Parsed project, solution and common MSBuild XML; checked project-reference targets.
- Confirmed the core references abstractions only.
- Checked source tree and packaging files.
- Validated shell check-script syntax.
- Attempted the build via `scripts/check.sh`: blocked because the execution environment
  does not contain the .NET SDK (`dotnet: command not found`).

At this local stage no successful compilation or runtime test was established. No Android device
test or live ChatGPT account test has been established. Do not deploy the prototype with
production credentials.

## First GitHub verification

Baseline commit: `a7a789006794b23e385eeadcef274df4ae83a057`.
[Quick checks run 1](https://github.com/ivmu5/Laveyana.AI/actions/runs/51677815740)
compiled all nine projects with zero build warnings or errors. All 15 core tests and the
first seven host-check groups passed. The separate-process test failed while negotiating a
new named-pipe connection immediately after a successful probe (connection reset by peer).
The ChatGPT harness was not reached because the original runner stopped at the first failing suite.

The repair retains listening instances for the host lifecycle, adds a rapid reconnect regression
scenario, and expands the fast CI matrix to both Linux and Windows. All independent test suites
are executed after a successful build, even if an earlier test suite fails. Verification of
the repaired revision must be established by the corresponding CI run.

## Delivery

The baseline source was submitted to GitHub by the repository owner.
The integration workspace intentionally holds the first provider beside the common contracts;
provider repository extraction follows a verified contract build and versioned package workflow.

The project uses the LavPulse noncommercial license terms adapted for Laveyana.AI.

## R02–R03 development batch

The fast verification matrix now includes the new standalone host and security projects,
account-bound provider registration, authenticated IPC v2, per-client/provider admission,
and installation/discovery lifecycle checks. The integration solution has twelve projects.

Prepared coverage includes:
- 16 core scenario groups, including distinct provider instances and pre-dispatch account rejection.
- 14 host/IPC scenario groups, including mutual proof, replay/reflection, deny-by-default,
  account/session grants, queue bounds, cancellation, and the original interprocess regressions.
- 4 platform scenario groups covering installation metadata, credential files, runtime bindings,
  and the actual host executable lifecycle.
- 15 ChatGPT fake-HTTP scenario groups, including explicit account matching.

The CI run for the reviewed batch head is the source of truth for build and runtime results.
No live provider credential or Android device test is implied by these deterministic checks.

## R04–R06 implementation batch

The fast solution now includes the neutral Android transport and durable task projects
and their deterministic harnesses. The existing provider harness checks PKCE, expired
and duplicate callbacks, state/client mismatch and consent denial. The actual desktop
host lifecycle harness exercises submitting a durable task, listing IDs, cursor paging,
cross-client denial, restart reattachment and deletion. The task harness includes
a separate worker process terminated during execution to verify conservative recovery.
See the exact reviewed CI head for the outcome of these tests.

The Android-specific client and host projects are built separately by the Android
adapter compilation workflow, on explicit review branches or manual dispatch. The
workflow does not install or run APKs on a device. No live ChatGPT account test is
performed by any CI workflow.

[Initial R04–R06 quick checks](https://github.com/ivmu5/Laveyana.AI/actions/runs/52397380526)
successfully built all 16 quick projects and passed 64 deterministic groups on Windows
and Linux, with zero build warnings/errors. Initial Android compilation installed the
workload and SDK successfully; compilation caught an ambiguous Android/System
`OperationCanceledException`. The client now explicitly references the .NET cancellation
exception. The corrected branch head must pass both workflows before merge.

Corrected revision `581b60f27e4771c7f6beeb24530a6370cbf5b45f`:
[quick checks](https://github.com/ivmu5/Laveyana.AI/actions/runs/52397713160)
passed the same 64 groups on both platforms. The separate
[Android workload build](https://github.com/ivmu5/Laveyana.AI/actions/runs/52397713161)
successfully built both `net10.0-android` adapter libraries with zero build warnings
and errors. Device and installable APK verification remain outstanding.


## R05/R06 continuation

Android opt-in CI builds standalone host and diagnostic APKs. The fast solution
adds content tests, Android durable and file transport tests, and an actual desktop
host attachment roundtrip/restart isolation check. GitHub CI outcomes are authoritative.
Device testing and live-account testing remain separate.

[Initial continuation quick checks](https://github.com/ivmu5/Laveyana.AI/actions/runs/52400980637)
passed all 74 deterministic groups on Linux and Windows with zero build warnings/errors.
Initial Android compilation built both Binder libraries and the host APK; the diagnostic
APK exposed an ambiguous Android/System cancellation exception. The corrected diagnostic
uses the System type, the host uses the modern notification icon overload, and initial
APKs explicitly preserve reflection-based JSON metadata.


## Rich transport and pinned workflow checks

The extended quick solution verifies authenticated rich named-pipe invocation,
legacy compatibility, malformed envelopes and invalid terminal streams,
cancellation, grant denial and bounded requests. Shared content checks cover
Unicode-safe deltas, embedded client account and tool policy, and selection
pinning. The actual desktop host lifecycle check transfers a file, requests
a rich fixture copy, and verifies its metadata before deleting it. Android
transport checks use a neutral dispatcher fixture; opt-in workload CI compiles
the real Binder adapter and standalone APKs. Results must be read from the exact
reviewed head. No device or live-account test is claimed.

[Initial rich transport quick checks](https://github.com/ivmu5/Laveyana.AI/actions/runs/52454047572)
passed all 84 deterministic scenario groups on Ubuntu and Windows (19 projects,
one test analyzer warning CA2022, zero errors). The malformed-peer test now
checks the return count of its deliberate one-byte EOF read. Verify the corrected
head separately.
