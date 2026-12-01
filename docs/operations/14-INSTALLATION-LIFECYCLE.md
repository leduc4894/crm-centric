# Installation lifecycle operator notes

Status: partial implementation. Guarded activation, rotation and restore reconciliation are not complete. The configured authorization gate remains closed; these notes do not establish deployment readiness or Wave 3 acceptance.

An owner/admin can request disable or uninstall. CRM commits a local deny fence and returns `503 INSTALL_DISABLE_PENDING` while issuer and Vault revocation are outstanding. Retry the same operation using its original `If-Match` and actor to obtain the terminal result. A list page containing a pending installation and GET for that installation return the same pending status. An operation that exhausted its retry limit remains fenced and needs reconciliation; never reactivate it by editing the database.

The isolated disable worker uses its own PostgreSQL login. An authorized operator provisions an existing role with `crm-migrate --installation-disable-role <role>` and supplies a protected profile via `InstallationDisable__ProfileFile`. Start the worker image with `--disable-worker`; its default mode remains the separate manifest worker. The role has no direct table access. Provisioning a role does not create it or prove process or credential isolation.

The owner-only profile is strict JSON with these fields (example identifiers and hosts are placeholders):

```json
{
  "issuerOrigin": "https://issuer.example",
  "realm": "crm",
  "databaseFile": "/run/secrets/disable-db",
  "databaseRole": "installation_disable",
  "applicationRole": "crm_app",
  "adminTokenFile": "/run/secrets/issuer-admin-token",
  "vaultUrl": "https://vault.example/",
  "vaultMount": "integration",
  "vaultTokenFile": "/run/secrets/disable-vault-token",
  "privateNetworks": ["10.0.0.0/8"]
}
```

All referenced files must be owner-only, non-symlinked and kept under operator-controlled, non-writable directory ancestors. The database connection must identify the dedicated role and use `SSL Mode=VerifyFull`; parameter logging must be disabled. The bearer token must have only the authority required to disable and read the exact issuer client. The process reloads files on each scan, so the token refresh process must replace the protected file before it expires. Keycloak and Vault connections require trusted HTTPS, pinned allowed addresses and current locally cached certificate revocation data; certificate-provided network fetches are disabled. Configure the narrow Vault policy described in [receiver trust](13-RECEIVER-TRUST.md), including no undelete or metadata mutation.

The disable worker also reconciles every issuer provisioning intent for the installation. It disables each possibly created Keycloak client and retires its exact `issuer-client` Vault version before completing the disable, alongside the challenge credential. A missing or uncertain issuer credential remains pending; the worker does not treat absence as proof of retirement. Its Vault token needs the same narrowly scoped read, metadata-read and version-delete permissions on the issuer-client paths as on challenge paths, with undelete, destroy and metadata mutation denied.

Issuer preparation has a separate worker and database login, provisioned with `crm-migrate --installation-issuer-role <role>`. Start the worker image with `--issuer-worker` and `InstallationIssuer__ProfileFile` pointing to an owner-only profile with the same fields as the disable profile plus `"gateAudience": "<configured-gate-audience>"`. Use dedicated database, issuer and Vault credentials appropriate for preparation; the issuer role creates and verifies disabled clients, and Vault access must be restricted to the challenge and issuer-client paths required by this worker. The same file, transport, network and credential-refresh protections described above apply. Each approved action audience receives a separate disabled client. Preparation alone does not enable a client, deliver its credential, activate the installation or open the gate. The worker retries failed preparation after a delay while approval remains valid; inspect correlated diagnostics and repair the underlying provider or configuration problem.

An installation may have issuer bindings for multiple approved audiences. A supplemental binding must match a disabled client prepared for that installation and audience. Disable keeps a primary binding for its initial issuer fence and reconciles every prepared issuer client and secret before completion. Once supplemental bindings exist, the binding migration refuses downgrade; use a forward fix rather than removing security history.

The worker's normal scan checks the dedicated role and file freshness and processes bounded tenant pages. Provider outages, lost responses, privilege drift or a changed profile leave the operation pending and produce a correlated diagnostic without credentials. After the configured attempt limit, repair requires an operator-controlled recovery procedure; no production retry-reset tool has been implemented. The one-shot command `--reconcile-disable <tenant-uuid> <installation-uuid> <original-revision>` exists for targeted recovery with the same profile and protection, but is not a substitute for the automatic worker.

The independent recovery barrier and coordinated restore primitives are tested locally, but an enforced production restore/reconciliation workflow is not yet available. Never restore either PostgreSQL or Vault and simply reopen the gate: reconcile all security changes and credentials made after the recovery point first. Gate activation remains blocked until that procedure and independent receiver/issuer enforcement have been proven.


### Cancellation during credential preparation

When the current approval has a challenge intent and has yet to publish an active generation, PATCH disable and DELETE persist a pending disable intent linked to that challenge generation. DELETE also persists its distinct uninstall request. The installation lock serializes the fence with credential preparation. The issuer intent rows identify potential client and Vault effects even in `secret_writing` and `client_creating`. Keep those rows and their challenge history throughout reconciliation.

These cancellations remain pending. The active-generation worker cannot claim them. A delayed Vault CAS write can create version 1 after cancellation, and a delayed Keycloak POST can still create a disabled client. A missing provider object, timeout, disabled client observation or previous preparation receipt cannot complete the operation. The retirement executor described below records per-effect observations. Automatic cleanup and terminal completion remain closed. Downgrade must use a forward fix once a preparation cancellation exists.

#### Retirement observations

The unregistered preparation retirement executor accepts a tenant, installation and original revision. Its isolated database login needs exactly the two retirement functions and an operator-created tenant enrollment matching both login name and OID. The application, issuer authority and active-generation disable worker receive no new grants. Every read and receipt write checks the current enrollment and the disabled installation under lock. Provider I/O runs outside the transaction. The receipt records the cancellation operation, generation, provider operation, purpose, binding fingerprint, observation, time and original cancellation correlation.

For an issuer intent that reached client creation, the executor checks the stored realm, UUID and deterministic client ID against the protected issuer profile and verifies disabled status. A missing client leaves that step outstanding. Before deleting a Vault version it verifies the restricted retirement policy, reads the exact bound value and commits a binding receipt. On retry, this receipt allows the executor to recognize previously deleted version 1 from retained metadata. Missing metadata or a provider outage leaves the observation outstanding. Repeated calls advance the same operation. Rollback refuses to remove a recorded enrollment or observation.

`INSTALL_RETIREMENT_OBSERVED` means the executor recorded the required observations for this generation. DELETE still returns `503 INSTALL_DISABLE_PENDING`. A current disabled Keycloak client does not establish a persistent provider-side reservation against deletion and later recreation. Similarly, a Vault observer's own restrictions do not establish that other identities cannot remove metadata and recreate the path. Verify provider-side authority, retained identity and receiver-copy revocation before introducing a terminal transition.


#### Vault source and retry order

Before a challenge or issuer writer sends its first CAS request, the preparation path reads the Vault cluster UUID and KV v2 mount UUID, accessor and mount path. It hashes those fields together with the configured origin and records the pin in the same database transaction that enters the writing state. The intent keeps that pin across leases and process restarts. A writer with an existing intent must match its original provider. An overwritten or newly mounted engine at the same URL has a different pin.

Retirement verifies the pin before provider work and again before recording either Vault observation. Exact-binding and version-retirement receipts carry the pin. An intent from before this migration has no trusted source pin. Cleanup stays pending for that intent, even if a provider at the current URL returns a matching path. Preserve pre-migration receipts as history. The migration assigns no new identity to them. Access to the cluster and mount identity endpoints is required for these checks. The checks identify the responding provider under the protected routing and TLS profile. They do not establish continuity across arbitrary privileged restores or a route deliberately switched during an individual request.

A bounded reconciliation call advances a durable per-installation cursor before contacting a provider. The next call starts after the last selected effect, including when that effect timed out, was missing or its worker stopped. Within each effect the issuer check, exact-bound read and version retirement retain their required order. A missing effect can keep the installation pending while other effects are retired. The challenge pin identifies the Vault for the entire generation. Before an issuer enters a provider-write state, PostgreSQL locks the exact tenant, installation, approval, generation and challenge row and checks its pin against the selected provider. It also checks existing issuer intents in that generation. A different mount returns `INSTALL_ISSUER_VAULT_GENERATION_REMEDIATION` before the Vault CAS request.

Existing generations with a missing challenge pin, an unpinned issuer that entered provider work, or conflicting pins remain pending. The retirement executor returns `INSTALL_RETIREMENT_GENERATION_REMEDIATION` and the preparation receipt guard declines confirmation. The migration preserves the historical pins and receipts. An operator must investigate each original provider and any external effects before a future audited remediation can resolve that history.

### Rotation prerequisites

The current installation schema supports one active generation. Challenge preparation persists one intent per tenant, installation, approval revision and purpose. Its only supported purpose is `challenge`. The issuer binding writer also requires the active generation when an installation is active or degraded. Reusing either writer to manufacture a second live generation would bypass fresh approval or give the challenge credential a new purpose.

The 24-hour overlap in the [webhook protocol](../contracts/WEBHOOK-PROTOCOL.md) applies to webhook verification keys. Before implementing overlap, the webhook ingress verifier needs a tenant- and installation-bound key lookup and a check of revocation and expiry in the transaction that accepts the event. The outgoing authorization check separately requires an unambiguous issuer, client and receiver audience mapping. A second enabled OAuth client or an old challenge response supplies neither proof.

For a suspected compromise, fence the installation using its existing disable operation. Retain the correlation ID and reconcile outstanding effects. A pending response means that external revocation is still outstanding.

The local preflight consumer requires its caller to supply the intended tenant, installation, work item, lease token, actor issuer and subject, and generation from the pending operation. A mismatch returns false before consuming the challenge. A matching context permits the existing transactional challenge and health checks. Independent issuer, receiver and recovery evidence is still required before implementing the transition to active.

Before CRM commits `active` in production, verify credential delivery to the intended recipient and exercise a protected action on the independently deployed receiver. Confirm from the receiver's durable effect records that it creates no new effect in each of three cases: the gate denies the request, the gate is unavailable, and the credential belongs to the wrong generation. The guarded activation commit must require current evidence for that installation and generation.

Keep production activation closed while this evidence is outstanding. Isolated fixtures can exercise two fresh generations through their consumers, including rejection at the exact cutoff, immediate denial after compromise, concurrent rotation and disable, and recovery after a lost acknowledgement.

### Delegated activation challenge egress

The local authority spends one activation challenge permit in PostgreSQL. The COMMIT is the authorization point for one attempt with a maximum five-second budget. A committed revocation ordered before authorization blocks the attempt. A revocation ordered after authorization can precede DNS, connection and POST, and the authorized attempt can still reach the receiver. The executor checks the resolved addresses against the committed policy and dials a literal allowed address. Challenge delivery does not activate an installation.

On `INSTALL_COMMIT_UNKNOWN`, the executor withholds dispatch. Check the spent permit and use the grant correlation ID for reconciliation. A spent permit alone does not prove that the receiver saw a POST. Repeating the grant cannot resend it. Health, recovery admission and coordinated key retirement remain prerequisites for production activation. The bootstrap connector has its own DNS and consumption ordering in [ADR-023](../architecture/13-ADR-023-INSTALLATION-CONTRACT.md).

### Delegated receiver health observation

An operator may enroll the same authority to send one GET to the complete health URL selected from the signed manifest. Enrollment pins its origin and a hash of the full URL. It requires the publisher's health capability and the approved and operator-authorized origins. The executor authenticates the peer and binds the request to the same grant, issued challenge, nonce and generation. The previously committed challenge-send permit and a fresh CRM proof check precede health authorization. A spent challenge-send permit records authorization only. The receiver may never have received that challenge.

Health uses a distinct one-use permit, bounded by the same deadlines and DNS/IP controls as challenge dispatch. Clearing both health target columns revokes future health authorization for that grant. Re-enrollment is required to restore it. Revoking challenge-send permission alone leaves the independently enrolled health permission in effect for a previously spent challenge permit. Clearing response verification also denies health. An acknowledged permit allows an attempt even if a later revocation precedes network dispatch.

The result records an in-process observation of a successful HTTPS response containing the expected health status. The durable permit records the attempt authorization. The response can become stale before another system commits and supplies no issuer, Vault retirement or recovery evidence. A restored CRM database may rewind both permits. Production activation must reconcile independent history and coordinate provider retirement before it can consume the challenge and commit the active generation, binding and audit.

For health reconciliation, inspect the grant's health permit and its consumed timestamp. If COMMIT was acknowledged by PostgreSQL but the executor lost the acknowledgement, the permit is spent and the executor does not start a GET. Retry with the same grant is denied. If revocation commits before health authorization, the receiver sees no GET and the health permit remains unset. If revocation commits after authorization while its acknowledgement is still withheld, releasing that acknowledgement can start one GET within the remaining budget. An acknowledgement arriving after the five-second budget expires cannot start a GET, even though the permit is already spent. Operator monitoring of the module's readiness endpoint provides no evidence about the signed health target.

### Live token observation for a prepared issuer client

A prepared client is disabled. Keep it disabled until an authorized enablement protocol can reconcile the external side effect after timeout, crash or restore. The disposable module-realm drill enables one such client with fixture operator authority to exercise the subsequent observation.

The internal observation receives the expected installation, generation, issuer, action audience, approved scopes, gate introspection identity and trusted provider endpoints from its caller. It loads current signing keys and checks the actual access token. The client ID must match the deterministic client for that generation and action audience. Both client_id and azp must name that client. Its audiences must be exactly the action audience and gate client ID. Its scopes must exactly match the approved set. The RS256 signature, issuer, bearer type, issue time, expiration and maximum five-minute token lifetime are checked. The gate credential sends the same token to live introspection, which must report active with matching issuer, client ID, azp, full audience set, scopes and expiration. Keys and introspection have a maximum five-second local observation budget. The result is sampled once and grants no reusable authorization.

A valid signature can outlive revocation. The drill checks that the same token still validates cryptographically after revocation while Keycloak returns HTTP 200 with active=false and the new observation fails. Provider trust, isolation of the gate credential and stable endpoint routing are operator responsibilities. The local drill uses a TLS test endpoint forwarding to disposable Keycloak. Production still requires the authority to derive the expected tuple from a current CRM enrollment, prevent key/client retirement racing final activation, reconcile independently witnessed state after restore, and commit challenge consumption, generation binding and audit together.

### Enrolled primary issuer observation

An operator may enroll a short-lived primary-client observation while registering the complete set of prepared issuer bindings. This transaction revalidates the signed manifest, approval, exact per-audience scopes, current receiver trust, preparation receipt and generation. The grant binds its opaque capability to the original preparation peer certificate, a separate reader login and the observed primary-client state. Its deadline is the earliest of 60 seconds, the approval deadline and the current lease deadline.

The authority holds the capability, reader credential, trusted TLS roots and provider profile. Its worker-facing operation accepts the token over the authenticated peer connection. Grant identity selects the tenant, installation, generation, primary audience and scopes. The provider profile pins the issuer origin, realm, gate client and credential. JWKS and introspection use the fixed Keycloak paths under that realm. A mismatch with CRM prevents sending the credential.

The reader closes its transaction before provider traffic. After successful introspection, the authority reads the current grant and proof again under fresh CRM locks and rechecks token expiration and the five-second observation budget. Deleting the grant invalidates subsequent reads. Revocation during an in-flight call can withhold the result after Keycloak has already received the request. This protocol samples both systems and depends on trusted custody, current provider routing and independent recovery. It covers the primary prepared client. Secondary clients, a production listener, coordinated provider enablement/retirement and atomic activation remain outstanding.

The snapshot function serializes timestamps in UTC and binary fields in hex for both enrollment and verification. Caller sessions retain their own display settings. On upgrade, a short-lived grant previously generated with different formatting can fail its digest check. Enroll again through the operator workflow so the current evidence is revalidated. Downgrading restores session-dependent formatting.

### Complete issuer observations

An operator can explicitly enroll the complete approved client set when registering prepared issuer bindings. Before saving the grant, the transaction validates each destination and scope set against the signed manifest and approval, then compares the distinct client operations to the prepared receipt and all bindings and intents for that generation. The complete grant also pins the primary observation, individual bindings and intents. An existing primary-only grant cannot request a complete observation. After upgrading, apply the updated narrow reader grants before using the authority.

The caller supplies exactly one token per enrolled audience, ordered by the audience's PostgreSQL C collation. The database supplies the expected client, audience, scopes and issuer for each position. The authority samples every client serially within one five-second budget, uses the earliest token expiration, and rechecks the entire CRM snapshot after the provider calls. Missing, wrong or inactive tokens and CRM evidence changes withhold the result. A timeout also withholds the entire result. With many clients the budget can expire before all have been sampled.

Each Keycloak response describes that client at its own sampling time. A client checked early can be revoked while the authority checks another. Success produces no reusable allow or durable activation evidence. Provider enablement/retirement coordination and independent recovery admission remain prerequisites for activation.

### Combined local activation preflight

The trusted authority enrolls its receiver and complete issuer checks for a single tenant, installation, generation, work lease and worker certificate. Both enrollments must succeed. The receiver enrollment requires a confirmed SSH credential delivery, and the issuer enrollment requires all prepared bindings. The two enrollment transactions can leave an unused short-lived capability on partial failure. The authority drops its local capability in that case.

The same authenticated worker connection first checks the number of supplied tokens against the complete CRM enrollment. With a matching count it issues a challenge, sends it over policy-constrained HTTPS, verifies the receiver's MAC with the scoped exact Vault version, checks the signed health URL and observes all enrolled Keycloak clients. The result after these steps is `INSTALL_ACTIVATION_BARRIERS_PENDING` with a correlation ID and challenge ID. The command performs no activation write. Challenge and health egress permits can be spent before a later check fails. Reconciliation of an ambiguous step uses the correlation ID from that step.

Keeping the checks in one operation binds their installation context. It does not make Vault, the receiver, Keycloak and CRM share a transaction. Provider retirement can occur between samples, and recovery can rewind local state. Without independently enforced provider coordination and recovery admission, leave challenge consumption, active generation and activation audit pending.

### Activation hold during combined preflight

The unregistered combined preflight places a persistent hold on the installation in the same PostgreSQL transaction that creates its receiver delegation. A missing delivery receipt rolls back both writes. If subsequent issuer enrollment fails or a COMMIT acknowledgement is lost, inspect the installation before retrying. The first successful receiver enrollment establishes the hold ID; re-enrollment reuses that ID. The receiver and issuer observations do not release the hold.

PostgreSQL rejects active or degraded state, assignment of an active generation, removal or replacement of the hold, and deletion or re-identification of a held installation. A rejected activation rolls back all changes in the same transaction, including challenge consumption. A separate challenge-only transaction still has its existing semantics. Downgrade requires that all installations be free of holds. There is no release command in this version.

This hold protects ordinary DML on the current CRM database after enrollment. Preexisting installations require new enrollment. Restore from a snapshot predating enrollment, trusted schema administration, and external Keycloak or Vault changes require independent coordination. A future activation transaction must check independently authorized recovery and retirement evidence before it can consume the challenge, write active bindings and append its audit entry.

The installation table also checks holds before PostgreSQL truncates it, including a cascading truncate. The statement trigger scans installations across all tenants under the table lock. It requires read committed isolation and a complete tenant inventory. A principal with separate TRUNCATE privileges receives a fresh diagnostic correlation when any hold blocks the statement. Privileged schema changes and physical restores remain outside the trigger boundary.
