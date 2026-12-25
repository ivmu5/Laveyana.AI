# Laveyana.AI.Providers.ChatGPT

An initial **text-streaming transport adapter**, not a complete ChatGPT sign-in implementation. It uses documented Sign in with ChatGPT plan-usage endpoints and requires a host-supplied, authorized OAuth credential.

## Integration status and eligibility

The current Sign in with ChatGPT documentation describes access for open-source partners and selected private clients. Laveyana's noncommercial source-available license does not establish eligibility by itself. Dynamic registration, account admission, consent, and account/model/workspace access remain unverified. Confirm the integration's eligibility or obtain the applicable client access before enabling real sign-in; do not infer availability from this adapter, sample credentials, or tests.

The HTTPS transport host for plan-authorized requests is `api.openai.com`, as documented for Sign in with ChatGPT. This adapter does not provide an ordinary API-key option or automatic alternative billing. It accepts a credential only through the host's OAuth token-source contract and requires both direct-plan permission and resource-invocation permission. The token source is a security boundary: it must supply credentials obtained for the intended account and workspace through an authorized OAuth integration, validate identity and grants, refresh when necessary, and provide expiry metadata. It must not pass unrelated credentials.

The provider's constructor accepts the caller's already validated, opaque account-registration ID; no OAuth secrets are passed through Laveyana.AI's common request or service contracts. One instance represents one selected account; requests must explicitly match that account. Register separately configured instances through account-bound Core aliases when using multiple accounts. The host owns account selection, consent, refresh/revocation, secure credential storage and user-facing account management. Do not retain tokens in source control, configuration samples, log output or the IPC request.

## First supported slice

- Fetch the selected account's model catalog from the documented `GET https://api.openai.com/v1/models` route, consuming its visible model list and retaining server order.
- Send OAuth Bearer credentials per request to `POST https://api.openai.com/v1/responses`.
- Submit explicit caller-provided user and assistant text history with persistent output disabled and streaming enabled. No implicit remote conversation history is used.
- Consume bounded UTF-8 SSE events, return text and refusal deltas as user-visible text, and require a structurally valid terminal response whose status is completed.
- Return stable domain errors, preserving sanitized HTTP status, provider error code and request ID on server errors.
- Propagate caller cancellation without an application retry or fallback.
- Reject unsupported modalities, tools, system messages, mismatched account IDs and provider-hosted session IDs before sending the inference request. The caller manages message history.
- Create a host-owned HTTP client with `ChatGptProvider.CreateHttpClient()`, or inject an equivalent client without redirect or automatic-retry handlers; do not dispose it until requests complete. Use cancellation tokens for operation deadlines.

Catalog entries expose the adapter's implemented text/streaming contract only; actual per-model inference permissions are determined by the selected account and server admission. A catalog entry is not a guarantee of inference success.

Not implemented: interactive OAuth registration, authorization callback and code exchange, token/identity verification, secure persistence, refresh rotation, account management UI, persistent remote sessions, multimodal inputs, hosted tools, local tool calls, file upload/download, model-specific capabilities, confirmed account eligibility or live inference. The current documented plan-usage route does not provide access to existing ChatGPT website conversations.

## Checks

The dependency-free console test project exercises the transport with fake HTTP responses; run:

```sh
dotnet run --project tests/Laveyana.AI.Providers.ChatGPT.Tests
```

These tests do not contact ChatGPT, authenticate a real account or validate entitlement. A build-and-test run and an explicitly authorized integration test must be completed before treating this transport as operational.

## Official documentation

- [Sign in with ChatGPT](https://developers.openai.com/siwc)
- [Quickstart and integration availability](https://developers.openai.com/siwc/quickstart)
- [Open-source and locally hosted apps](https://developers.openai.com/siwc/token-sharing-open-source)
- [Registration and sign-in](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)
- [Models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)
- [Error recovery](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery)
- [Preview limitations](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations)

- [Responses streaming event schemas](https://developers.openai.com/api/reference/resources/responses/streaming-events)
