# Laveyana.AI.Host

Windows-first standalone, unelevated per-user process, not a Windows Service. The host can
also run on .NET-supported Linux/macOS desktop environments. The install registration
describes the local endpoint and **the existing host binary**; it does not copy or deploy files.
Publish or build the application to a stable location before installing it.

For a Windows framework-dependent build, invoke the executable from its output directory:

```powershell
.\Laveyana.AI.Host.exe install
.\Laveyana.AI.Host.exe provision --client-id LavForge
.\Laveyana.AI.Host.exe start
.\Laveyana.AI.Host.exe status
.\Laveyana.AI.Host.exe stop
.\Laveyana.AI.Host.exe uninstall
```

All commands accept `--install-dir PATH`. The default path is the current user's local
application data directory under `Laveyana/AI`. The data pipe's default name derives from
the current Windows user SID (Unix: username); installations under custom paths may specify an
explicit distinct `--pipe-name NAME`.

- `start` launches the same installed executable without privilege elevation or shell
  interpolation and waits for cooperative readiness. `serve` runs the host in the foreground
  and supports Ctrl+C.
- `status` distinguishes running, stopped, not-installed, unknown (invalid/unreadable
  manifest), and unavailable (registered but broken or busy).
- `stop` uses a separate same-owner lifecycle pipe and waits for the installation lock
  to release. It never uses an unverified PID or force-kills a process.
- `install` creates a bounded versioned manifest atomically and refuses an existing
  registration. An installed, stopped or damaged executable is never reported as
  absent by the data-plane discovery.
- `uninstall` requires a stopped host and removes only the manifest; provider configuration,
  credentials, executable and lock file remain. Remove them separately if desired. A subsequent
  installation can reuse retained client registration files.
- Installation, provisioning and revocation are explicit; no startup task or OS logon
  registration is created automatically. The application cannot restart the host implicitly.

## Credentials and providers

The manifest contains no secrets. A default runnable host has no live providers and,
until provisioned, no authorized clients. Explicitly registered providers and their exact
account/service binding and client permissions can be composed using `AiHostRuntime`.
The caller holds the installation lock and owns provider resources. No provider registration
is inferred from model identifiers or credentials.

The offline `provision --client-id ID [--provider-id ID]` command issues a new independent
random client secret. Optionally authorize that client to discover and stream against one
explicit provider alias. Omission gives authentication without provider grants. Provision
additional unique client IDs with the same command. Credentials are stored in the separate
owner-only `clients.json` service configuration and per-client `client.ID.json` file.
No key is passed as a command argument or printed. A client can load its file with
`LocalAiClientCredentialFile.Read()` and pass the result to `InstalledAiServiceDiscovery`.
Incompatible or inaccessible credential file protection is rejected, not downgraded.
On Windows the credential file has a protected DACL containing the current user
(local system may be allowed when validating manually protected files); on Unix the
group and other permission bits must be absent. This is **same-user authority**, not
sandboxing between applications with the same OS identity.

Revocation is offline: `revoke --client-id ID` requires a stopped installation, atomically
removes that client's registration, and removes its generated local credential file
where possible. Restart to apply configuration. Do not copy service configuration to
clients; additional client permission sets can be manually provisioned in the protected
service file using its versioned schema. Changes to live provider composition remain explicit.

`--test-fixture` (only for start/serve) registers the deterministic `test-echo` provider.
It is for testing only, not a live AI service. To access it, provision a client with
`--provider-id test-echo` before starting with `--test-fixture`.
A valid credential with no provider permission can authenticate but cannot query a model.
A service grants access only to registered provider bindings; permissions pointing at
unregistered providers fail startup. The default CLI registers no live providers.

## Client selection

```csharp
var installation = new AiInstallationManifestStore(
    AiInstallationManifestStore.DefaultInstallationDirectory);
var credential = LocalAiClientCredentialFile.Read(
    Path.Combine(installation.InstallationDirectory, "client.LavForge.json"));
var discovery = new InstalledAiServiceDiscovery(installation, credential);
var router = new AiClientRouter(AiClientMode.Auto, discovery, createEmbedded: CreateRuntime);
```

A malformed or unreadable manifest yields unavailable, never embedded fallback.
A missing manifest selects the known per-user default endpoint; an affirmative missing
registration after connection failure is the only service-absence signal. Authentication,
transport, version and operation failures remain explicit; they do not replay requests.

The owner-only lifecycle control pipe is not exposed as an AI provider and never carries
data-plane credentials. OS same-user processes share authority to start/stop the host. Data
requests are separately authenticated/authorized by the service protocol.
