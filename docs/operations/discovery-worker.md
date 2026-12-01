# Installation discovery worker

Run the Release build of `src/Platform.DiscoveryWorker` as its own process. Each invocation accepts one operator-selected tenant UUID, polls once, and exits. Schedule repeated invocations for every admitted cohort tenant. The scheduler can run multiple instances. Each reservation commits before HTTPS work and survives a worker crash. An expired lease makes the work eligible for another poll. Polling also closes exhausted requests. Five reservations or 15 minutes from the first reservation exhaust the budget.

Set `Integrations__InstallationProtocol=enabled` for the authorized cohort. Any other value disables the invocation. Supply the verifier login through the worker's secret configuration at `ConnectionStrings__DiscoveryVerifier`. Configure `Discovery__EventNamespaces` as a JSON object mapping module IDs to operator-assigned event namespaces. Omitted namespaces permit manifests without event declarations. Empty module IDs and null or blank namespace assignments stop the poll with DISCOVERY_CONFIGURATION_INVALID before it can reserve work. The production transport uses system TLS trust, pinned public addresses and same-origin HTTPS with redirects disabled. Certificate validation failure closes the request immediately with INSTALLATION_TLS_CERTIFICATE_INVALID. A dropped connection before certificate validation remains eligible for retry.

Private and on-premises addresses are denied. Operator-managed private-network allowlisting remains outstanding and blocks deployments that require discovery against those addresses.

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

Route the exact authenticated `POST /api/v1/integrations/installations/{installation-id}/approvals` operation to a separate Platform.Api process launched with `Integrations__ServiceRole=approval-verifier` and `Integrations__InstallationProtocol=enabled`. It serves only that operation. The ordinary tenant API still serves installation discovery, reads and lifecycle requests. It keeps its approval fallback fenced. Read-only mode also fences the dedicated service. Ingress must preserve the original bearer token, tenant selector, If-Match, body, status, ETag and response headers. Use TLS on the authenticated client and service hops. The verifier validates the access token with the CRM issuer/audience configuration and obtains the integrations.install permission from the current tenant membership of an active staff owner/admin. Forwarded identity or role headers carry no authority.

The separate process uses the ordinary restricted `ConnectionStrings__Platform` connection for authorization and precondition reads. Give only this process a separately authenticated `ConnectionStrings__ApprovalVerifier` connection to the **same CRM database**. Mount credentials via the deployment's protected configuration provider. The tenant API fails startup if supplied the verifier connection. Provision its dedicated PostgreSQL LOGIN on the operator-managed database with CONNECT, USAGE on schema platform, and EXECUTE on exactly the following two signatures. It requires no base table grants, ownership, role memberships, enrollment/revocation privileges or OpenBao credentials.

~~~sql
platform.approval_evidence(uuid,uuid,bigint,text,text)
platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid)
~~~

Provision and confirm exactly one initial inbound credential using the [proof-key operator procedure](09-OPENBAO.md). The service rereads the persisted manifest, detached signature, exact receipt URL, canonical origin and operator key. It verifies the signature without retaining the evidence-read transaction. Finalization locks publisher trust before the installation, rechecks live eligibility and exact provenance, locks the confirmed credential, and atomically commits the grants, audit, revision and new challenge. A successful response is the materialized installation with a strong ETag and state pending_approval. Read back the installation after an uncertain commit. A retry with the former ETag returns 412 if the approval committed. Failure of the audit write rolls back all approval effects.

The persisted challenge has a fresh nonce, operation ID, challenge ID, five-minute deadline and zero reserved sends. Initial approval permits no credential use or delivery by itself. The sender, receiver, revocation reconciliation and activation transaction are separate rollout gates. Every future claim, send and consume must recheck anchor revision/status, credential eligibility, approval binding, lifecycle and deadline. The stock local Compose bootstrap rejects extra database ACL grantees on warm startup. This topology and its ingress are operator-managed and have not been deployed.

### Reconcile revoked publishers

After migration 310, give a dedicated reconciliation login CONNECT on the database, USAGE on schema platform and EXECUTE on platform.reconcile_publisher_revocation(uuid). The application login must have no grant on this function. Mount the login configuration as a protected file and supply its path in `Revocation__DatabaseFile`. Run `Platform.DiscoveryWorker reconcile-revocation <tenant-uuid>` per tenant in the operator's complete inventory. Each invocation handles at most one installation and emits a safe status or reason and correlation ID. Reconciliation can run while discovery and installation creation are fenced. For a direct database poll, supply tenant_id as a psql variable containing the selected tenant UUID.

~~~sql
BEGIN;
SELECT set_config('crm.tenant_id', :'tenant_id', true);
SELECT platform.reconcile_publisher_revocation(:'tenant_id'::uuid);
COMMIT;
~~~

Repeat after REVOCATION_APPLIED or REVOCATION_RETRY. REVOCATION_IDLE completes that tenant's current pass. A lost commit acknowledgement can be retried. Installation disablement advances the detail ETag, invalidates outstanding challenges and revokes binding leases and keys in the same transaction. Audit retains the initiating publisher revocation's correlation ID. The worker retains the publisher queue entry for other tenants and subsequent passes. No outbound request is sent.

Migration 320 makes active catalog and credential eligibility depend on the installation's explicit current proof operation. The challenge must be consumed, the manifest hash and approved grants must still match, and the enrolled publisher key, fingerprint, origin and revision must still be live. Disabling or uninstalling clears the current pointer. The migration leaves historical pointers empty. Storage reads check authorization again after OpenBao returns, allowing publisher revocation to commit during I/O. The current release has no writer that consumes a challenge and sets the pointer. Restoring eligibility requires the future signed activation transaction.

Migration 330 checks provisioning intent, rotation, binding creation and lease claims against the installation and its publisher before storage access. A revoked publisher or disabled installation returns CREDENTIAL_INELIGIBLE. An active retry without live authority returns the same reason and omits the reference. A write already sent to OpenBao can finish. Reconciliation revokes its database lease, so a late completion returns PROVISION_LEASE_LOST and cannot reactivate the binding. Retain the storage record under the existing recovery and cleanup rules.

Continue polling upgraded tenants that already have a publisher revocation audit. If an earlier binary created a binding after that audit, the next poll revokes it and records PUBLISHER_REVOCATION_REPAIRED with the original revocation correlation. Subsequent polls return idle once all affected bindings and challenges are closed.
