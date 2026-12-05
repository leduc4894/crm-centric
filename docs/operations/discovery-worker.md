# Installation discovery worker

Run the Release build of `src/Platform.DiscoveryWorker` as its own process. Each invocation accepts one operator-selected tenant UUID, polls once, and exits. Schedule repeated invocations for every admitted cohort tenant. The scheduler can run multiple instances. Each reservation commits before HTTPS work and survives a worker crash. An expired lease makes the work eligible for another poll. Polling also closes exhausted requests. Five reservations or 15 minutes from the first reservation exhaust the budget.

Set `Integrations__InstallationProtocol=enabled` for the authorized cohort. Any other value disables the invocation. Supply the verifier login through the worker's secret configuration at `ConnectionStrings__DiscoveryVerifier`. Configure `Discovery__EventNamespaces` as a JSON object mapping module IDs to operator-assigned event namespaces. Omitted namespaces permit manifests without event declarations. Empty module IDs and null or blank namespace assignments stop the poll with DISCOVERY_CONFIGURATION_INVALID before it can reserve work. The production transport uses system TLS trust, pinned addresses and same-origin HTTPS with redirects disabled. Certificate validation failure closes the request immediately with INSTALLATION_TLS_CERTIFICATE_INVALID. A dropped connection before certificate validation remains eligible for retry.

Discovery and challenge dispatch deny private networks by default. On both worker processes the operator can set `Integrations__PrivateHttpsNetworks` to semicolon-separated pairs of canonical HTTPS DNS origin and canonical RFC 1918 IPv4 CIDR, with a single space in each pair. For example, `https://modules.example.net 10.40.8.0/24;https://branch.example.net:8443 192.168.2.10/32`. Bind each origin to its dedicated module addresses. Only the configured host and effective port gain access to that subnet. Private IPv6, loopback, link-local and other special-use ranges stay closed. Every DNS answer must pass before the worker dials the selected IP and validates the original TLS hostname. An invalid entry stops the poll before reservation. To revoke a route, stop in-flight workers, remove the entry and start new invocations. Unset the variable to remove all private routes.

Provision a dedicated PostgreSQL login through the operator's credential system. It requires database CONNECT, USAGE on schema platform and EXECUTE on these four routines:

```sql
platform.claim_install_discovery(uuid)
platform.discovery_anchors(text)
platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean)
platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid)
```

Keep this login independent from the API process, schema owners, publisher operators and credential managers. The verifier requires no direct table privileges. Run migrator role validation after provisioning to detect privileges reachable from the application role. Current discovery can produce a pending approval or a correlated terminal failure. Activation requires the remaining approval and signed challenge work.

For rollback, disable new worker invocations and wait for or stop in-flight workers before switching cohorts to read-only. Retain the database and issued receipt URLs. Migration downgrade guards preserve spent attempts and trust evidence. A production rollout still requires consumer coordination, historical classification, recovery rehearsals and the official patched OpenBao image.

## Initial approval service

Route the authenticated `POST /api/v1/integrations/installations/{installation-id}/approvals` and `PATCH /api/v1/integrations/installations/{installation-id}` operations to a separate Platform.Api process launched with `Integrations__ServiceRole=approval-verifier` and `Integrations__InstallationProtocol=enabled`. Route both PATCH body states by method and path. The verifier host uses its ordinary tenant connection for disable and its isolated verifier login for reapproval. The ordinary tenant API serves discovery, reads and uninstall. Its fallback for reapproval and approvals returns 503. Read-only mode also fences the dedicated service. Ingress must preserve the original bearer token, tenant selector, If-Match, body, status, ETag and response headers. Use TLS on the authenticated client and service hops. The verifier validates the access token with the CRM issuer/audience configuration and obtains the integrations.install permission from the current tenant membership of an active staff owner/admin. Forwarded identity or role headers carry no authority.

The separate process uses the ordinary restricted `ConnectionStrings__Platform` connection for authorization and precondition reads. Give only this process a separately authenticated `ConnectionStrings__ApprovalVerifier` connection to the **same CRM database**. Mount credentials via the deployment's protected configuration provider. The tenant API fails startup if supplied the verifier connection. Provision its dedicated PostgreSQL LOGIN on the operator-managed database with CONNECT, USAGE on schema platform, and EXECUTE on exactly the following four signatures. It requires no base table grants, ownership, role memberships, enrollment/revocation privileges or OpenBao credentials.

~~~sql
platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text)
platform.reapproval_result(uuid,uuid,text,text)
platform.approval_evidence(uuid,uuid,bigint,text,text)
platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid)
~~~

Provision and confirm exactly one initial inbound credential using the [proof-key operator procedure](09-OPENBAO.md). The service rereads the persisted manifest, detached signature, exact receipt URL, canonical origin and operator key. It verifies the signature without retaining the evidence-read transaction. Finalization locks publisher trust before the installation, rechecks live eligibility and exact provenance, locks the confirmed credential, and atomically commits the grants, audit, revision and new challenge. A successful response is the materialized installation with a strong ETag and state pending_approval. Read back the installation after an uncertain commit. A retry with the former ETag returns 412 if the approval committed. Failure of the audit write rolls back all approval effects.

The persisted challenge has a fresh nonce, operation ID, challenge ID, five-minute deadline and zero reserved sends. Initial approval permits no credential use or delivery by itself. The sender, receiver, revocation reconciliation and activation transaction are separate rollout gates. Every future claim, send and consume must recheck anchor revision/status, credential eligibility, approval binding, lifecycle and deadline. Production ingress and workload deployment remain operator-managed.

### Disable an installation

Read the installation detail and send its strong ETag in `If-Match` on `PATCH /api/v1/integrations/installations/{id}` with JSON body `{"state":"disabled"}`. A successful response includes the committed detail and ETag. Disable records the actor and correlation ID, revokes both credential directions and invalidates pending challenge work in one transaction. A peer that already received a request may finish it. Its proof cannot activate the disabled installation. Repeating disable with the current ETag preserves that ETag. A stale ETag returns 412.

To re-enable a disabled receipt, send `{"state":"active"}` to the same conditional PATCH endpoint. A successful response contains `pending_approval`, empty grants and the new strong ETag. The API verifies the stored signed manifest against the live publisher and records `installation.reapproval_requested`. A retry with the returned ETag preserves the revision and audit. A stale ETag returns 412. Missing, revoked or mismatched publisher evidence leaves the receipt fenced. Uninstalled receipts remain terminal.

Use a new inbound key and a new provisioning operation under the [operator procedure](09-OPENBAO.md). Confirm the fresh key, submit the approved manifest hash and scopes to the installation’s approvals endpoint using the pending ETag, then complete the signed challenge. Historical keys remain revoked and skipped work requires explicit replay. Migration 420 removes earlier application grants and checks the authenticated verifier login on the write. Downgrading 420 retains that guard and the restrictive application ACLs. After a recorded reapproval the database refuses downgrade through migration 410. Use read-only mode to fence mutations while retaining history.


On initial approval, an expired proof key is ineligible even when the key expires while approval waits for its lock. An installation with only expired keys stays at its current revision with no approved challenge.

### Reconcile revoked publishers

After migration 310, give a dedicated reconciliation login CONNECT on the database, USAGE on schema platform and EXECUTE on platform.reconcile_publisher_revocation(uuid). The application login must have no grant on this function. Mount the login configuration as a protected file and supply its path in `Revocation__DatabaseFile`. Run `Platform.DiscoveryWorker reconcile-revocation <tenant-uuid>` per tenant in the operator's complete inventory. Each invocation handles at most one installation and emits a safe status or reason and correlation ID. Reconciliation can run while discovery and installation creation are fenced. For a direct database poll, supply tenant_id as a psql variable containing the selected tenant UUID.

~~~sql
BEGIN;
SELECT set_config('crm.tenant_id', :'tenant_id', true);
SELECT platform.reconcile_publisher_revocation(:'tenant_id'::uuid);
COMMIT;
~~~

Repeat after REVOCATION_APPLIED or REVOCATION_RETRY. REVOCATION_IDLE completes that tenant's current pass. A lost commit acknowledgement can be retried. Installation disablement advances the detail ETag, invalidates outstanding challenges and revokes binding leases and keys in the same transaction. Audit retains the initiating publisher revocation's correlation ID. The worker retains the publisher queue entry for other tenants and subsequent passes. No outbound request is sent.

Migration 320 makes active catalog and credential eligibility depend on the installation's explicit current proof operation. The challenge must be consumed, the manifest hash and approved grants must still match, and the enrolled publisher key, fingerprint, origin and revision must still be live. Disabling or uninstalling clears the current pointer. The migration leaves historical pointers empty. Storage reads check authorization again after OpenBao returns, allowing publisher revocation to commit during I/O. Migration 340 introduces the signed activation transaction that sets this pointer.

Migration 330 checks provisioning intent, rotation, binding creation and lease claims against the installation and its publisher before storage access. A revoked publisher or disabled installation returns CREDENTIAL_INELIGIBLE. An active retry without live authority returns the same reason and omits the reference. A write already sent to OpenBao can finish. Reconciliation revokes its database lease, so a late completion returns PROVISION_LEASE_LOST and cannot reactivate the binding. Retain the storage record under the existing recovery and cleanup rules.

Continue polling upgraded tenants that already have a publisher revocation audit. If an earlier binary created a binding after that audit, the next poll revokes it and records PUBLISHER_REVOCATION_REPAIRED with the original revocation correlation. Subsequent polls return idle once all affected bindings and challenges are closed.

## Initial installation challenge

Run the following commands as separate workload identities. Each needs `Integrations__InstallationProtocol=enabled`, its own PostgreSQL LOGIN, CONNECT to the application database and USAGE on schema `platform`. Grant EXECUTE only on the corresponding functions. Keep service accounts, secret mounts and role memberships separate, including roles reachable through SET ROLE.

| Command | Database functions in schema platform | Configuration |
| --- | --- | --- |
| `challenge-prepare <tenant>` | `initial_challenge_preparation(uuid,uuid)`, `seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[])` | `ChallengePrepare__DatabaseFile`, `BaoOrigin`, `AppRole`, `RoleIdFile`, `WrappingTokenFile`, `MacKeyFile` (all use the same prefix) |
| `challenge-poll <tenant>` | `reserve_initial_challenge(uuid,uuid)`, `initial_challenge_evidence(uuid,uuid,uuid)`, `finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid)`, `consume_initial_challenge(uuid,uuid,uuid,bytea,uuid)`, `initial_challenge_result(uuid,uuid,uuid)` | `ChallengeDispatch__DatabaseFile` |
| `restart-challenge <tenant> <failed-operation> <fresh-reference> <fresh-credential-operation>` | `restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid)` | `ChallengeRestart__DatabaseFile` |

Give the preparer a wrapped OpenBao AppRole with read access to the scoped inbound credential data path. Supply fresh wrapping credentials for new logins. It checks the KV version, credential operation and provisioning MAC before committing three immutable SHA-256 values. Restrict its egress to PostgreSQL and OpenBao. Give the dispatcher HTTPS egress to approved module origins. Keep the OpenBao credentials, provisioning MAC and preparer login accessible only to the workloads that require them. Neither challenge login needs a table grant. Database administrators, workload administrators and the provisioning authority are trusted.

Each commitment binds the canonical expected peer HMAC to the operation and a distinct lease fence. The dispatcher receives a commitment and can derive its preimage from a valid callback response. PostgreSQL receives the per-attempt ticket transiently as a bound parameter, compares its hash, and locks and rechecks publisher trust, approval, grants, installation, challenge and key before activating. The commitment table stores neither the peer HMAC nor the ticket. Keep database and provider parameter logging disabled, including PostgreSQL `log_parameter_max_length=0` and `log_parameter_max_length_on_error=0`. Restrict tracing and diagnostics to reason, operation and correlation IDs.

Schedule preparation and dispatch per tenant frequently enough for the 300-second challenge lifetime. Preparation orders eligible approvals by initial issue time or their next preparation time and reserves a ten-second per-operation delay, capped at expiry, before contacting OpenBao. A failed key read leaves other approvals eligible and consumes zero sends. Continue dispatch polling during preparation outages so expired approvals reach remediation. Reservation charges one of three sends before network I/O. A lost sender retains its 20-second lease until expiry. Retry-After and the original expiry govern the next eligible dispatch. After an unknown commit the worker reads the durable result for the operation and fence. A retry records its original correlation on the attempt even after another reservation. A terminal reservation that never acquired a fence is identified by its closure correlation.

For remediation, give the operator read access to `integration.challenge_remediations` and USAGE on schema `integration` if queue inspection is required. In a tenant-scoped transaction set `crm.tenant_id` and inspect installation, operation, reason and correlation for rows with `successor_operation IS NULL`. Provision and confirm a fresh inbound key before running restart. A repeated restart returns the recorded successor. Rollback of migration 340 requires an empty challenge history. Preserve populated databases for forward repair.

The local HTTPS receiver exercises the callback contract independently. Cross-host DemoModule acceptance and restore drills are outstanding. Production requires an official patched OpenBao image.

## Isolated PostgreSQL workload bootstrap

Run `python3 -m unittest discover -s tests/Local -p test_workload_compose.py` from the repository root to rehearse cold and warm provisioning. The test uses a private temporary directory, a fresh Compose project and the pinned PostgreSQL image. It runs the root Compose configuration with `infra/compose/workload-bootstrap.yaml`, then removes its project, volume and temporary credentials.

The overlay runs database bootstrap first, followed by migrations and `crm-workload-bootstrap`. This last administrative job creates the logins and grants together in one database transaction. A second invocation authenticates each login and validates its grants. An isolated startup checks that all ten database passwords are distinct before it connects. It rejects membership in either base login as well as membership grants involving the workload logins. A changed password, removed routine grant, additional grant or unexpected database grantee also fails closed. Investigate the discrepancy before restarting workers. Keep the same overlay for warm starts of a provisioned volume.

`ensure_workload_secret_state` publishes seven independently generated password and connection-file pairs in a sibling `.workloads` directory with a project-bound manifest. The two administrative bootstrap jobs receive password files through read-only mounts. For an isolated workload test, mount only that workload's `crm_<name>_connection` file into its process. The approval service also uses the regular application connection for authorization. The operator retains custody of OpenBao AppRole, wrapping and MAC material separately.

| Database login | Workload |
| --- | --- |
| `crm_discovery` | Discovery poll |
| `crm_approval` | Approval verifier |
| `crm_proof` | Pending proof-key confirmation |
| `crm_reconcile` | Publisher revocation reconciliation |
| `crm_prepare` | Initial challenge preparation |
| `crm_dispatch` | Initial challenge delivery and consumption |
| `crm_restart` | Challenge restart |

The overlay provisions PostgreSQL only. Running the worker processes, exposing ingress and establishing OpenBao custody require separate setup. Production rollout remains gated on the approved patched image and acceptance drills.
