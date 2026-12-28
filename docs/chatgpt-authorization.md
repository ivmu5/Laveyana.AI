# ChatGPT plan authorization — R04 prerequisite

The ChatGPT adapter already accepts a host-owned source of validated ChatGPT plan OAuth
credentials and performs documented inference without a separate API key.

Official integration references:

- https://developers.openai.com/siwc/quickstart
- https://developers.openai.com/siwc/token-sharing-open-source
- https://developers.openai.com/siwc/token-sharing-open-source/sign-in
- https://openai.com/form/sign-in-with-chatgpt-interest/

The developer documentation describes plan usage for open-source partners and selected
private clients. Eligibility for Laveyana.AI's current noncommercial source-available
license has not been established. Do not equate public source visibility with eligibility.
Confirm the approved registration path for the intended local product and account before
starting interactive authorization. Do not change the license solely to assume eligibility.

Once eligibility is confirmed, implement the documented registration path in a separate
provider-specific authorization component:

1. Stable installation host identifier and per-account/workspace registration storage.
2. Interactive system-browser sign-in, PKCE, unpredictable state and OIDC nonce.
3. Registered callback binding, strict state/nonce validation, code exchange and ID token
   signature/issuer/audience/expiry validation using official provider metadata.
4. Explicit consent for the documented plan inference scopes; no conversion of an
   identity-only credential into an inference credential.
5. Secure account-scoped credential storage, refresh rotation, revocation and cleanup.
6. Source of validated current credentials for `IChatGptPlanTokenSource`.
7. Deterministic protocol/negative tests and a separately authorized live-account smoke test.

The local service application credential and the ChatGPT OAuth credential are unrelated.
Client applications must never receive the service's provider access or refresh tokens.
Existing website chats are not part of this provider's authorized session contract.

R04 remains gated; the transport's fake-HTTP tests do not establish live access.

## Prepared authorization component

`ChatGptPlanAuthorizationAttempt` prepares a consent URL and a one-time code exchange
for an already issued client identifier. It uses fresh PKCE S256, state and nonce; requires
the selected exact loopback callback; refuses mismatched client identifiers, duplicate
parameters, expired attempts and repeated exchange. Deterministic tests use only fixtures.
It does not register a client, open a browser, send code exchange requests, verify ID tokens
or store/refresh credentials. The host must implement these steps after eligibility and
registration are established. Never log the consent URL, callback or exchange body.
