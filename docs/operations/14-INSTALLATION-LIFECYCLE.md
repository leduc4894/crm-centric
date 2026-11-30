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

These cancellations remain pending. The active-generation worker cannot claim them. A delayed Vault CAS write can create version 1 after cancellation, and a delayed Keycloak POST can still create a disabled client. A missing provider object, timeout, disabled client observation or previous preparation receipt cannot complete the operation. Runtime registration requires a retirement executor with durable per-effect evidence, provider identity checks and recovery after uncertain writes. Downgrade must use a forward fix once a preparation cancellation exists.
