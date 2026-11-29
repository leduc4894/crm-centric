# Receiver trust configuration

The migrator can store the operator's receiver identity mapping. This stores configuration only: the authorization gate, actual mTLS peer authentication, current issuer and receiver revocation, receiver enforcement and activation are not yet available. Do not treat a stored mapping as proof of any of them.

Prepare an absolute-path JSON file with `expectedRevision` and `trust`. The latter contains `receivers` and `bindings`, as defined by the receiver trust parser. Receiver certificate fingerprints are lowercase SHA-256 hashes of DER leaf certificates. Bindings use exact issuer, client ID and audience and identify the receiver, tenant, installation, generation, scopes and status. Establish these values independently; do not take tenant or receiver identity from a module request. The first expected revision is zero; subsequent updates use the current revision.

Run the migrator as the platform schema owner with `--receiver-trust /absolute/path/to/config.json`. The command validates the complete snapshot, atomically records the next revision and emits a correlation ID without printing the file. A stale revision fails without overwriting newer configuration. If the result is `INSTALL_COMMIT_UNKNOWN`, inspect the stored revision and contents through the controlled operator database path before retrying; do not assume the update failed. Revocation requires a new revision marking the appropriate receiver or binding revoked; actual CA revocation checks and deployment enforcement remain separate prerequisites.

## Keycloak service-token compatibility

The isolated Keycloak 26.8.2 test uses separate confidential service identities for the issuing client and CRM's introspection client. The access token contains both the receiver audience and the CRM introspection client's audience; CRM still validates the receiver audience and the exact issuer/client mapping. Since Keycloak 26.6.2, introspection returns inactive when its authenticated client is absent from the token audience. Keep that validation enabled and include the introspection client explicitly rather than enabling the compatibility bypass. [Keycloak upgrade guide](https://www.keycloak.org/docs/26.6.4/upgrading/)

The local fixture also checks the service client's assigned `client_id`, rejects an attempted override in the token request, verifies the JWT and compares live introspection, and checks an explicitly revoked token becomes inactive. This is a focused test of one configuration, not evidence that a deployed issuer prevents every client or user from editing claims, or that all previously issued credentials have been revoked. Establish those properties for the actual deployment before enabling the gate.

In the same isolated profile, disabling the issuing client caused fresh token requests to fail and introspection to report an already issued token inactive, while offline signature validation of that token still succeeded. This observation applies to the tested version and configuration; verify the deployed issuer and do not substitute an offline JWT check for current revocation. A successful disable response alone also does not prove that the remote receiver consults the gate or that the client cannot later be re-enabled.

The unregistered Keycloak disable adapter requires system-trusted TLS and locally cached, current certificate revocation data. It does not fetch certificate-supplied revocation URLs, which would bypass the pinned issuer network policy; missing or untrusted revocation evidence causes failure. The deployment must provision and refresh that cache through its trusted network process before the adapter can be enabled.

Each exact `(issuer, client_id)` is permanently reserved for its original tenant, installation and credential generation, even if its mapping is later removed. Multiple audiences may share it only for that same binding. Provision a new client ID for a new credential generation; this prevents a delayed issuer-side disable from targeting a different installation or generation. Migration rejects conflicting historical mappings and preserves them for operator reconciliation. This reservation compares the exact issuer string: operators must also prevent the same underlying issuer/client from being reintroduced through a different issuer alias or hostname; alias identity has not yet been independently attested.

The CRM receiver-chain verifier, issuer-introspection client and issuer-disable adapter restrict this offline revocation mode to Linux or Windows. The introspection client also requires current, locally cached revocation evidence; an unknown certificate revocation status fails closed. On macOS, .NET can treat offline revocation as online and fetch revocation data, so it is rejected rather than bypassing network policy. [Microsoft .NET cryptography platform notes](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography#x509chain)

The issuer-disable adapter and example receiver's gate client use a fresh TLS connection for each request and disable TLS session resumption, so a prior authenticated connection is not reused after certificate trust changes. Current trusted CRL data and the operator's current receiver/issuer policy are still required; a fresh handshake alone does not prove an updated revocation list has been supplied.

The unregistered Vault replay-reservation primitive writes one create-only KV v2 path per receiver and check ID. It is not a working authorization gate or a trusted clock. Its Vault must have independently durable storage and recovery from the CRM database, and the gate identity must not have delete, destroy, metadata-delete, policy administration or mount administration rights. Do not restore the Vault to an earlier state while allowing checks: that can erase reservations. Unknown write results and existing paths are denials; reservations must not be pruned until a separately verified retention and recovery protocol exists. The local Vault fixture uses in-memory storage and is not evidence of deployment durability, independent recovery, trusted time or safe production TLS/egress configuration.

The optional unregistered time evidence binds the Vault response's HTTP Date to the same new reservation, checks agreement with the caller's clock and expires using a monotonic timer. HTTP Date is not a signed time service: it is meaningful only when the authenticated Vault endpoint and its independently maintained clock are trusted, intermediaries cannot rewrite it, and the transport enforces the required TLS and egress policy. The local fixture does not establish any of those deployment properties. This evidence is one-use and provides a freshness recheck; a future authorization caller must perform that recheck after commit before returning any decision. It does not itself authorize an action.

The unregistered pinned Vault client requires an operator-allowed HTTPS origin, rejects DNS responses containing any disallowed address, establishes a fresh TLS connection without session resumption, and requires current locally cached revocation evidence. Its custom-root option exists only for isolated tests; the older plain constructor does not establish the pinned egress profile and must not be used as evidence for enabling the gate. Production configuration, trusted clock and operational independence still require verification.

The API exposes the authorization-check HTTP boundary and requires a direct TLS handshake with a presented client certificate, strict JSON and a five-second deadline. Its runtime loads an operator profile for each check; a missing or invalid profile fails closed with 503. Kestrel's listener must be configured to request and validate client certificates before direct mTLS can work; forwarded client-certificate headers are not used. The isolated HTTP integration tests use fixture certificate validation, not production revocation or deployment proof.

An operator can provision a pre-existing, isolated login role with `crm-migrate --integration-gate-role <role>` while supplying the usual migrator connection and application-role configuration through the protected deployment environment. The command grants only the gate-specific functions and validates that the role is not privileged, a member of other roles, able to read application tables, or able to grant its capabilities. Set PostgreSQL `log_parameter_max_length` and `log_parameter_max_length_on_error` to zero for the role; the runtime checks both on every connection. Credentials and connection details belong only in protected files or the secret provider. This command provisions database capabilities only: it does not configure the issuer, receiver, Vault or trusted clock.

Set `IntegrationGate:ProfileFile` to an absolute path to an operator-owned JSON profile. The profile and each referenced file must be regular, non-symlink files accessible only to their owner, in directories not writable by group or other users. The current Linux implementation accepts exactly these fields:

```json
{
  "issuer": "https://issuer.example/realm",
  "audience": "https://module.example",
  "jwksUrl": "https://issuer.example/realm/protocol/openid-connect/certs",
  "receiverCaFile": "/protected/receiver-ca.pem",
  "databaseFile": "/protected/gate-database",
  "databaseRole": "integration_gate",
  "applicationRole": "crm_app",
  "introspectionUrl": "https://issuer.example/introspect",
  "introspectionClientId": "crm-gate",
  "introspectionSecretFile": "/protected/introspection-secret",
  "vaultUrl": "https://vault.example/",
  "vaultMount": "replay",
  "vaultTokenFile": "/protected/vault-token",
  "privateNetworks": ["10.0.0.0/8"]
}
```

The recommended `jwksUrl` mode fetches the issuer's current keys for each check; key rotation therefore does not require editing this profile. The endpoint must be the trusted issuer's operator-verified key source. Only RSA signing keys of at least 2048 bits are accepted, and the key response must remain fresh through the decision. The database connection file must use PostgreSQL `SSL Mode=VerifyFull` and the exact gate role. The JWKS, introspection and Vault endpoints require system-trusted TLS, current locally cached CRLs and allowed addresses. Files are rechecked during each request, and changes cause denial. An optional static-key profile replaces `jwksUrl` with `keyId`, `publicKeyFile` and Unix `keyValidUntil`; that timestamp must be no more than five minutes away and requires an external refresh process. A trusted independently maintained Vault clock, durable independent recovery, issuer profile and actual receiver enforcement remain deployment prerequisites, not established by the configuration alone.

The unregistered disable-intent function durably fences local authorization and records a pending revocation before any external call. A pending or in-progress revocation prevents reactivation and provisioning. This is not completion of disable or uninstall: issuer-side and receiver-side revocation and their reconciliation are not yet wired, so the function must not be used to return a successful management response.

The unregistered issuer-binding operation records the exact Keycloak origin, realm, client UUID and client ID against one tenant/installation/generation after checking the current receiver mapping. Bindings are immutable and the same issuer/client or physical origin/realm/UUID cannot be reassigned. The trusted operator must independently obtain and verify the UUID from the intended issuer; recording a binding does not prove issuer or receiver behavior, and host aliases for the same physical issuer must not be used to defeat uniqueness. A production operator entrypoint is not yet available.
