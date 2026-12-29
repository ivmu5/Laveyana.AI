# Standalone Android host and device diagnostics

`src/Laveyana.AI.Android.App` is the Android host APK project (`com.laveyana.ai`).
`src/Laveyana.AI.Android.Diagnostic` is a separate Android test APK project (`com.laveyana.ai.diagnostic`). Both target .NET 10 for Android, with minimum Android API 28. The production integration remains provider-neutral; this APK intentionally has no configured live AI provider or live OAuth credentials. The optional local diagnostic fixture produces deterministic text without network access.

## Install and configure

On a development machine with .NET 10, Android workload, JDK and Android SDK configured, build both APKs:

```sh
dotnet workload install android
dotnet build src/Laveyana.AI.Android.App/Laveyana.AI.Android.App.csproj -c Debug
dotnet build src/Laveyana.AI.Android.Diagnostic/Laveyana.AI.Android.Diagnostic.csproj -c Debug
```

Find the signed APKs under each project's `bin/Debug/net10.0-android/`. Install the host first, then the diagnostic APK, using `adb install -r <signed-apk>`. Both must be signed with the same test signing key for the host's Android signature permission. Use a separately managed signing key for actual distribution; never commit signing keys or passwords. Debug signing alone grants no application access, and there is no debug authentication bypass. The host still checks explicit package and certificate grants on every call.

1. Open **Laveyana AI Host**. The host starts disabled; the Activity displays the exact current SHA-256 APK signing fingerprint. Copy the fingerprint for the diagnostic client's expected-host pin.
2. Tap **Add same-signed diagnostic client**, or enter the full `com.laveyana.ai.diagnostic=SHA256` line. The package and fingerprint are explicit; the client must be signed with the signature-permission key. Add additional granted package/pin lines only when you trust those apps. Android makes a client that binds visible to the service; the manifest also lists both diagnostic packages. If package/signature resolution fails, authorization is denied.
3. Enable **local diagnostic fixture** for deterministic fixture requests. Separately enable **file transfers** only if you want all explicitly listed apps to access their own service-owned file spools. Both switches default off. Save, or **Save and start service**.
4. Allow notifications on API 33+, then tap start again. Android must allow the foreground notification and its channel; otherwise the host stays disabled. The host only starts from a user action in its visible Activity. The notification has a **Stop** action. The service does not auto-start on boot, restart after process death or silently run in the background without user activation.
5. Open **Laveyana AI Diagnostic**, paste the expected host certificate pin and run **Run full fixture checks**. Use **Run file transfer checks** only if the host file-transfer switch was enabled.

## Lifecycle and storage boundaries

The unexported foreground controller owns start/stop and the visible notification. The exported `com.laveyana.ai.HostTransportService` endpoint requires `com.laveyana.ai.permission.BIND_AI` with `signature` protection. Its externally supplied start intents cannot activate it. The controller starts the Binder component only after foreground activation, and owns one immutable runtime/access/grant composition for that foreground generation. Repeated start commands are not additional host instances. A same-signature app that binds before user activation receives no usable Binder; installed-but-disabled discovery is `Unavailable`, not `NotInstalled`, and must not trigger embedded fallback. Stop first invalidates old Binder references and rejects new operations, then awaits cooperative dispatcher/durable shutdown and stops the components. Existing clients must release stale bindings before a new service generation can be bound; Android may cache a previous Binder for an outstanding binding.

The controller declares Android 14+ `specialUse` foreground service type and a manifest subtype explaining the user-enabled local request broker. It starts with the corresponding type on API 34+ and uses the ordinary foreground API on older Android versions. Distribution through Google Play would require review of the declared foreground-service use case; packaging and device verification are not distribution approval. Android may still stop an app/process or hide notifications if the user later revokes notification permission. The user can also stop the host through the Activity or Android settings/task manager. The implementation does not request battery-optimization exemptions or background-start privileges.

The host stores its configuration in the application's private `NoBackupFilesDir` using a bounded, atomic file replacement. Unchanged exact package/signature grants preserve their internally generated client identifier and credential across host generations. Removing a grant and later adding it again, or changing the pinned signer, creates a new owner identity; previously retained task/file records are not automatically transferred to that new identity. No credentials are shown in UI, sent to client apps, or logged. The app does not import provider tokens. Android's app sandbox is the local protection boundary (not protection against root or a compromised host UID); Android backup is disabled. A malformed configuration blocks startup rather than silently resetting the registration store.

The underlying durable task/file stores are also private and bounded. Configuration revocation does not automatically erase old owner records; they remain inaccessible to a new registration. A successful diagnostic test deletes its own task, session and uploaded file. If a failed test leaves data behind, inspect/clean it using the authorized recovery APIs, or clear the host's local app data only if you deliberately want to delete **all** host grants and task/file records. Uninstalling or clearing app data is destructive. There is no operator-wide orphan-record deletion UI in this first host application.

## Opt-in device verification

The diagnostic APK exposes basic checks through its UI, and `scripts/android/device-check.sh` drives the same checks using `adb` on a test device. These tests are separate from regular .NET CI; they require installed, signed APKs and manual host configuration/activation. Run from the repository root with the actual expected host certificate fingerprint (64 hex characters; colon separators are accepted):

```sh
bash scripts/android/device-check.sh HOST_PIN stopped
# Start the configured host with fixture enabled, then:
bash scripts/android/device-check.sh HOST_PIN allowed
bash scripts/android/device-check.sh HOST_PIN wrong-pin
bash scripts/android/device-check.sh HOST_PIN client-death
bash scripts/android/device-check.sh HOST_PIN host-death
# Restart the host manually after the host-death test.
```

The allowed suite checks discovery, model catalog, ordered streaming, account/session deny cases, cancellation and another request, simultaneous requests, durable task completion and ordered event cursor reads across reconnects. The client-death test deliberately occupies both fixture provider slots, force-stops only the diagnostic app, and requires the next suite to pass before the abandoned fixture's delay expires. Host-death deliberately force-stops the host during a stream and expects failure rather than a successful replay/fallback. These are intended for a dedicated test device, not for interrupting production work.

For explicit file-transfer permission tests, save/start the host with files disabled and then with files enabled:

```sh
bash scripts/android/device-check.sh HOST_PIN attachments-denied
# Stop, enable file transfers, save, and start:
bash scripts/android/device-check.sh HOST_PIN attachments
```

The file suite uploads a deterministic 70 KiB payload in small bounded chunks, verifies offset and SHA-256 metadata, downloads and compares every byte, and deletes the attachment. No provider file inference is implied by file transport. The denied case verifies that enumerating the file store fails closed (`CapabilityNotSupported` when the entire feature is disabled, or `AuthorizationDenied` when the service supports files but the client has no grant).

The full diagnostic suite now also checks rich text. In the diagnostic Activity,
choose **Run rich file echo** with file transfers enabled to verify a second,
provider-published 70 KiB attachment by metadata and byte comparison, then delete
both files. Use **Verify fixture tool is denied** while the fixture tool switch
is off. Stop the host, enable **Allow only the diagnostic app to request the
fixture tool**, save/start and choose **Run fixture tool data check**. That switch
defaults off, applies only to the explicitly granted standard diagnostic package
and authorizes one synthetic tool name. It returns tool-call data, never executes
a tool. These rich scenarios require the updated APKs; the extra checks are
manual Activity actions (not the existing shell scenarios).

To test a same-signed app with the signature permission but no package grant, build another diagnostic APK from the same project with a different application ID. Preserve the first APK before rebuilding; use the same test signing key:

```sh
dotnet build src/Laveyana.AI.Android.Diagnostic/Laveyana.AI.Android.Diagnostic.csproj -c Debug -t:Rebuild -p:DiagnosticDenied=true
# Install com.laveyana.ai.diagnostic.denied. Do not add a grant for this package.
bash scripts/android/device-check.sh HOST_PIN denied
```

For host-absent discovery, use a test device/profile where the host was never installed and execute `bash scripts/android/device-check.sh HOST_PIN absent`. Do not uninstall a configured host merely to test absence. For stop/restart testing, use the notification Stop action and the stopped/allowed scenarios; also verify the notification is removed and restricted clients do not fall back. The script does not reset or clear Android device logs.

The API signatures used for foreground-service types, notification operations, and Binder callbacks were checked against .NET Android API documentation. The Android special-use foreground-service and automatic package-visibility requirements are documented at:

- https://developer.android.com/develop/background-work/services/fgs/service-types
- https://developer.android.com/training/package-visibility/automatic

Actual APK compilation, manifest merge/signing inspection, multi-APK device lifecycle behavior, performance/ANR checks and the above device tests must be reported separately from successful SDK-only tests. A successful Android build alone is not device verification.

The initial host/diagnostic APKs intentionally disable trimming and AOT
compilation and enable reflection-based JSON serialization. This preserves
the existing wire and task-store serializers in Release as well as Debug.
Source-generated JSON contexts and measured startup/package optimization are
follow-up work; verify device behavior before changing these settings.
