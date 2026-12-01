# Draft ADR — Issuer authority custody and recipient fencing

**Status:** Proposed, feasibility unproven; no runtime registration or deployment authorized by this document. This records the direction selected for evaluation in [Task 1's plan](../superpowers/plans/2026-12-01-wave-3-plan-2-task-1-authority-chi-tiet.md). It does not supersede the existing installation contract or claim a breaking contract decision is approved.

## Context and decision to evaluate

The original remaining-work plan proposed delegating exact Keycloak client management permissions to an issuer worker. This would leave Keycloak able to accept a granted permission or later worker operation after CRM has revoked its lease. Instead, evaluate a separate authority that owns the Keycloak and Vault credentials, derives every client and secret target from current tenant-bound intent, and exposes only disabled-client preparation. The worker receives neither credential nor client-management grant. The authority may require `manage-clients` in a dedicated module realm; that privilege affects **every client in that realm**, not just one tenant. Compromise can therefore affect all tenants sharing it. A dedicated module realm protects the separate CRM login realm but is not tenant isolation.

This is a proposed internal architecture change, not proof of safe permanent cancellation. No client enable, credential delivery or active transition belongs to it. The existing CLI `--issuer-worker` returns `INSTALL_ISSUER_AUTHORITY_REQUIRED` before loading a credential; the private preparation and retirement cores are not registered as a production listener.

## Principals and trust boundaries

| Principal | Intended capability and consequence if compromised | Current evidence and constraint |
|---|---|---|
| Worker login and mTLS certificate | Claim and request its enrolled tenant work; cannot administer provider or read another tenant's credential | Tenant-bound certificate/login/lease tables and restricted functions exist; verify role state at runtime. |
| Authority DB executor | Read approved execution plan and write bounded intent/receipt for enrolled lease; not a provider administrator merely by DB identity | Functions and role validation exist. They are CRM-local and a restore can rewind them. |
| Proposed provider mutation custodian | Send only admitted provider requests; compromise of its authority credential affects all clients in the module realm and the Vault paths it can write | No deployed custody process or recipient-enforced fence exists. Isolation and exclusive access must be independently demonstrated. |
| Retirement executor | Read bound Vault version, retire exact version and observe disabled exact client; no right to create Vault reservations | Scoped retirement login/functions and Vault policy validation exist; they cannot restrict other privileged identities. |
| Ledger registrar/closer and independent witness | Admit exact operation or close a generation; retain history outside the recovery domain of CRM/provider | This issuer ledger and its independent operational custody are not implemented. Ledger ownership must be separate from worker and provider admin. |
| Keycloak realm/cluster admin | Create/update/delete clients, mapper/realm settings, change admin permissions and restore | Can bypass or delete any reservation; production custody, audit and recovery exclusion have not been established. |
| Vault operator/root and storage administrator | Write/delete metadata, remount engine, restore or change policies | Can bypass retirement ACL and erase CAS history; cluster/mount pin sampled before/after I/O does not bind a request atomically. |
| Network/PKI operator | Route or replace provider endpoint and manage CA/CRL | Protected origin, certificate, routing and identity continuity must be controlled for the entire operation, including recovery. A single TLS sample is not an immutable backend proof. |
| CRM database owner, migration/recovery operator | Change tables/roles and restore local state | Privileged DDL or restore can remove local fences; independent exclusion and history required. |
| Fixture administrator | Bootstrap realm, Vault policies and faults in disposable containers | Fixture admin access is test scaffolding, never production least-privilege evidence. |

No inventory above establishes the live stage's actual role grants or who controls them. Collect and verify those separately with an authorized deployment review; do not print credentials or infer a privileged principal is absent from a narrow worker policy.

## Request and state

A worker sends canonical `tenantId`, `installationId`, `workId`, positive `leaseToken`, `operation=prepare`, and `correlationId` over authenticated mTLS. No caller-provided realm, client UUID, scope, actor or secret is trusted. Authority resolves these from approved signed intent and current lease. Internal outcomes are `prepared_disabled`, `denied`, or `reconciliation_required`, each with reason and correlation; none grants activation.

For `(tenant, installation, generation, operation, provider, target fingerprint)` the proposed durable record transitions `intent_recorded → admitted → observed | result_unknown`, and generation admission transitions `open → closing → closed`. Admission linearizes at a durable recipient-side commit that binds the operation to the exact recipient identity and generation. Closing linearizes at a durable recipient-side commit that prevents new admissions; it is **not** terminal success. `closed` requires evidence that every admitted operation has either completed or been rejected at its point of effect, all effects were retired/disabled as required, and independent history was verified. An unknown response remains unknown until that exact operation is reconciled; absence on one sample is insufficient.

All proposed records must enforce uniqueness for exact operation and immutable request fingerprint; retries with different tenant, generation, target or request digest deny. Different tenant generations cannot share a closable record. The signer/correlation and audit record must not contain secrets. A short PostgreSQL transaction may serialize ledger state, but no PostgreSQL transaction remains open during provider network calls; this database record alone cannot fence a provider operation already sent.

## Provider feasibility and missing enforcement

**Vault KV v2:** CAS=0 prevents another create while original version metadata survives on the same engine. The API used by the current adapter does not accept an expected mount UUID/accessor on an individual write or delete. Deleting metadata permits CAS=0 again; a remount at the same route is a different engine. A separately sampled identity, narrow role or timeout cannot prove that the actual mutation reached the sampled engine, nor distinguish an erased history from a never-created path. No installed recipient extension enforcing atomic generation admission/closure has been identified.

**Keycloak 26.8.2:** exact client UUID/client ID uniqueness creates a useful conflict while the row persists, but removal or restoration of that row permits recreation. A service identity can create a disabled client in a dedicated module realm; its authority role can affect the rest of that realm. The existing admin API does not receive the CRM generation fencing token in the transaction that creates a client. No installed extension that serializes a durable close against that transaction has been identified.

**Candidate requiring separate design and implementation:** provider-side extensions or other independently enforced recipient mechanisms would have to validate immutable provider identity and a signed/verified generation admission inside the same authoritative transaction that applies each mutation, persist a terminal result, and atomically refuse new admissions after close. They must retain or reconcile the closed history across provider restore. Vault and Keycloak need independently demonstrable enforcement; a sidecar that merely forwards requests, holds a lease, or closes a connection is not that mechanism. No existing extension, implementation, transaction integration, release or operational availability is asserted here. Do not deploy a provider extension until its design, version compatibility, independent security review, migration and rollback are documented. CRM must not execute arbitrary module/plugin code.

An alternative architecture is acceptable only if it proves the same point-of-effect properties and exclusive custody, including requests admitted immediately before closure and provider/ledger restore. Restricting administrators and routes is an operational prerequisite and reduces exposure, but it is not by itself evidence that an unknown in-flight request has finished. When the result cannot be established, retain `reconciliation_required` indefinitely and preserve the operation ID.

## Evidence matrix

| Existing evidence | Missing proof | Decisive test |
|---|---|---|
| Real mTLS lease, current approval and exact disabled-client preparation in local fixture | Runtime peer/custody roles and route cannot bypass authority | Real separate processes, wrong peer/tenant/lease, role catalog checks and zero provider calls on denial |
| Vault CAS=0 rejected after retirement while metadata persists | Atomic binding of mutation to original engine and continuity across metadata deletion/restore | Pause actual admitted provider mutation; remount/erase/restore under controlled test and prove rejection or durable unknown without success |
| Keycloak UUID/client conflict while row persists | Durable generation close when row is deleted/restored and an earlier POST arrives | Recipient transaction overlap, delete/restore and late POST; verify no usable client and no premature terminal success |
| Receipt recovery after an actual lost PostgreSQL COMMIT response | Recipient operation outcome and independent history survive process/ledger/provider rollback | Drop real recipient ACK after commit, kill/restart, restore independent earlier snapshots and reconcile exact operation |
| Sampled provider identity and constrained retirement token | Exclusive custody and retained security history across administrator/network changes | Verify actual privilege, routing, administrative exclusion and missing witness fail closed; run separate recovery drill |

See [handoff](../handoff/2026-12-01-wave-3-plan-2-handoff.md) and tests `CancellationReservationTests` for exact local evidence. Provider fixture services share local administrative control and are not operationally independent witnesses.

## Migration, rollback and stop condition

Current persisted intents/receipts cannot be silently treated as recipient-enforced evidence. Preserve them and quarantine operations whose provider identity, exact effect or preexisting history cannot be independently established. Do not backfill a fence merely from the current snapshot. Changes to role/function schemas need forward migration and negative privilege/tenant tests. Once admissions or terminal records exist, downgrade must refuse loss of evidence; restore must keep all consumers closed until the ledger, recipient history and external recovery epoch are reconciled. Any public-contract break requires its own ADR, migration and consumer tests.

Deployment sequence, only after proof and separate task authorization: provision independent operator-controlled custody and witness, pin and verify provider identities and issuer configuration, migrate/quarantine historical operations, verify process and provider role boundaries, exercise local and remote failure drills, then permit the separate operational gate to consider opening. Rollback stops admission and keeps the gate closed; it cannot erase history or assert cancellation of already sent provider requests.

**Current decision:** feasibility is blocked for terminal closure on the existing provider integrations. Continue independent fail-closed tests; do not add a mutation listener or mark Task 1 complete until an implementable mechanism and the tests in the plan establish both recipient fencing and recovery continuity.
