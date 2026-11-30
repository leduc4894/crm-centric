# Security writes and independent recovery evidence

The production authorization gate remains closed. A WAL segment can reach R2 after the client receives a successful database commit. The live PITR drill established that one selected restore point could be replayed. It did not establish which later security mutations had already been acknowledged. Recovery needs an independently retained record of that boundary.

## Receiver trust publication experiment

The unregistered ReceiverTrustWitness coordinator covers only the ordered receiver-trust snapshots. Its counterpart is a dedicated PostgreSQL database with its own [witness schema](../../infra/recovery/receiver-trust-witness.sql). The CRM database keeps its existing head, full history and tenant-scoped client ownership records. The experiment also requires a separate [local attempt fence](../../infra/recovery/receiver-trust-local-fence.sql). Neither experimental schema is installed by application migrations. The witness keeps a stable stream UUID, revision, caller-supplied operation UUID, SHA-256 digest and a separate confirmation row. The witness stores no snapshot content. Preserve the approved exact bytes independently if they may be needed to repair a restore.

The trusted coordinator runs the following sequence for a specific stream and operation.

1. Validate the proposed snapshot and durably claim the next revision and its exact digest at the independent database. The previous revision must already be confirmed. The same operation can retry its own claim. A competing operation cannot occupy that revision while the claim remains unresolved or after a confirmation.
2. Compare the pinned witness stream to CRM's head and contiguous history. Only the exact pending tail may be missing. Within a CRM-only transaction, serialize retries of the same operation, then invoke the existing CRM trust replacement with its expected revision and original operation UUID.
3. Reread the committed history. Verify revision, operation, content digest, recomputed hash of the snapshot bytes, and equality of the CRM head to the last history row. Only then ask the witness to commit the matching confirmation. The coordinator acknowledges only after witnessing a definite result and comparing the histories again.

If the existing ownership trigger rejects assignment of an issuer/client to a different tenant, installation or generation, PostgreSQL rolls back the replacement in a subtransaction and commits a local immutable rejection for that stream, operation, revision and digest. After independent readback of this local fence, the coordinator records a terminal rejection at the witness. Both attempts remain in the witness ledger when a different operation subsequently publishes the same revision. A delayed CRM retry sees the local fence and cannot publish the rejected operation. Reconciliation compares every rejection fence as well as the applied history, so a restored CRM missing a fence cannot match. A lost local or external rejection acknowledgement requires the original operation ID and exact bytes. Other exceptions, stale head conflicts and unknown commits create no terminal rejection. No call to the witness is made while a CRM transaction or reader is held, and vice versa.

A lost claim acknowledgement, interrupted CRM commit, or lost confirmation acknowledgement yields an unknown result with the original operation correlation. Retry with the same operation, revision and exact bytes. While a claim remains unresolved, ordinary history comparison refuses a match. An acknowledged retry only verifies the committed state; it cannot rewrite CRM to make an older restore appear current. Operator intervention is required if a reserved digest cannot be reconstructed or a conflicting CRM revision wins. Never delete a pending claim to resume writes.

A comparison is one observation of this stream. Independent databases take separate snapshots. A later mutation can invalidate the comparison immediately. The helper performs no state repair, issues no epoch and cannot authorize an action. Recovery must remain blocked while comparison and all other reconciliation are in progress.

### Role and deployment boundary

Install the witness schema only on a separately administered cluster. Its owner stays outside CRM and the ordinary coordinator role. The coordinator needs CONNECT, schema USAGE, SELECT on stream/claims/confirmations/rejections and EXECUTE only on trust_witness.record(uuid,bigint,uuid,bytea,integer). It needs no table mutation or schema ownership grants. The dedicated coordinator is trusted to read the real committed CRM state before requesting confirmation. A party holding that coordinator credential can invoke the SQL function directly. The database cannot independently attest to another cluster's contents. For stronger separation, require an independently administered attestor that reads the authorized CRM source over a pinned, read-only identity before signing confirmation.

The production operator command currently calls the existing local replacement function directly. There is no production wiring for the witness. The test explicitly shows that an out-of-band local write makes histories disagree while it is present. Restoring a checkpoint from just before that untracked write can make the histories agree again. This is why **all** writers and acknowledgements must pass through the enforced publication boundary before relying on it for recovery. Separate schema owner/migrator access from routine operation, continuously verify role grants, and control privileged maintenance and backups. A direct database owner, superuser, independently rolled-back witness, cloned UUID or compromised coordinator falls outside the demonstrated guarantee.

The test uses two PostgreSQL server processes and independent data volumes under one Docker daemon. Production must pin the witness identity and stream out of band, authenticate both transports, protect its data from rollback/deletion, and recover it independently. A database in the same VPS or a second schema inside CRM cannot establish that failure domain.

## Other security changes to cover

| Current path | Recovery gap |
|---|---|
| Tenant creation, invite acceptance, membership role/status changes via LifecycleStore and MembershipEndpoints | A locally committed membership revoke or transfer can disappear in a restore. Bind the tenant, actor, target, version and operation to an externally acknowledged record for every writer. |
| Installation approval/egress consent via InstallationEndpoints.DecisionAsync, its request functions and workers | Acknowledging enqueue and acknowledging the final worker effect are separate events. Cover the exact reviewed scope/origin set, lease fencing and final worker commit. |
| Activation, disable/uninstall, issuer-binding ownership and receiver-client ownership | Reconcile generation and revision fences and permanent reservations, including changes outside the trust snapshot history. Prevent reusing a past identity after rollback. |
| Vault replay reservations and recovery barrier via VaultKv2SecretStore and IntegrationRecoveryController | Lost or rolled-back reservations can make old requests look new. Pin the barrier before restore and require independently durable reservation history and a new verified epoch. |
| Keycloak client/role state, Vault secret version retirement and receiver delivery | SQL intent and receipt cannot reverse an external late write. Reconcile each physical provider identity, generation, version, outstanding operation and receiver copy. Preserve uncertainty when a provider is unavailable. |

For wider coverage, one option is a physically separate synchronous PostgreSQL witness/standby with independently administered storage, authenticated identity and an externally verified durable replay endpoint. Enforce the commit policy for every writer, including maintenance and direct SQL; demonstrate cancellation/unknown acknowledgement, timeline continuity, restore through the exact independently known endpoint and both tenants' security state. This still needs a separate protocol for Vault, Keycloak and receivers.

An alternative is an independently controlled append-only claim/confirmation service shared by all security writers. A service could implement this state machine over an object store only after proving conditional updates, immutable retention, isolation of delete/overwrite permissions, ordering and independent restore. The current R2 backup credentials, archive and monitoring bucket do not enforce publication at CRM commit or HTTP acknowledgement. The stage currently has neither an independently operated witness database nor a mandatory all-writer service. Fail closed during witness outage or ambiguity. The existing [receiver trust recovery barrier](13-RECEIVER-TRUST.md) and [WAL runbook](16-STAGE-WAL.md) continue to apply.

## Freeze an existing tenant for a membership baseline

The optional [membership cutover SQL](../../infra/recovery/membership-cutover-freeze.sql) lets a trusted migration operator fence writes before taking a baseline. Installation creates a private schema and two functions. Activation requires a separate, explicit call per existing tenant. Both steps are offline preparation for a future witnessed writer. The demo has not activated this fence.

Install the script once as the table owner with psql error-stop enabled. For activation, set the psql variable `tenant` to the reviewed UUID. In a dedicated connection run:

```sql
BEGIN;
SET LOCAL lock_timeout = '3s';
SELECT membership_cutover.freeze(:'tenant'::uuid);
COMMIT;
```

Activation briefly locks both tables across tenants while installing the triggers. On lock timeout, abort the transaction and retry during a quieter window. A repeated activation raises a duplicate-trigger error; inspect both table triggers before proceeding. After commit, writes involving that tenant in `platform.memberships` or `platform.invites` roll back, including writes through the old SECURITY DEFINER functions. Other tenants can resume writes. The app retains its existing read and execute privileges. An operation that makes no row change may still succeed. The operator role controls DDL and TRUNCATE and must stay isolated from all runtime roles.

Keep the tenant frozen until the complete tenant baseline has an independently confirmed identity and digest and all successor writers can validate it. A restore from before activation can lack both triggers. Recovery must independently verify the freeze or the successor writer boundary before admitting traffic. During an abandoned cutover, a trusted operator may return to legacy behavior by dropping only the two triggers named `membership_cutover_<tenant UUID without hyphens>` from `platform.memberships` and `platform.invites` in one transaction. This explicitly abandons baseline continuity; take a fresh baseline for the next attempt.

### Enroll and verify a frozen baseline

Install [the CRM digest function](../../infra/recovery/membership-baseline.sql) after the freeze schema. Install [the witness schema](../../infra/recovery/membership-baseline-witness.sql) on an independently administered PostgreSQL cluster with durable storage and fsync enabled. Its operator supplies the generated `membership_witness.identity.id` through an independent channel. Retain the identity, endpoint and trusted certificate outside the CRM restore set. Both connections to the operator command require VerifyFull TLS. Distinct host/port profiles alone cannot establish physically independent storage.

On CRM, grant the operator reader USAGE on `membership_cutover` and EXECUTE only on `digest(uuid)`. On the witness, grant the verifier USAGE on `membership_witness` and EXECUTE on `matches(uuid,uuid,bytea)`. Give a separate, temporary enrollment principal the additional EXECUTE privilege on `enroll(uuid,uuid,bytea)`. Neither principal needs table writes or DDL. Supply these profiles privately via `ConnectionStrings__Platform` and `ConnectionStrings__MembershipWitness` to the migrator process.

After committing the freeze on trusted current CRM state, run `crm-migrate --membership-baseline enroll <tenant-uuid> <witness-uuid>`. The command checks both always-enabled freeze triggers and computes a tenant-bound SHA-256 over every membership and invite row, including all columns, in UUID order. Only the digest goes to the witness. The first enrollment for a tenant is permanent under the scoped role. Competing or delayed enrollment cannot overwrite it. A separate connection reads the committed witness result, then a fresh CRM connection recomputes the frozen digest. A lost COMMIT acknowledgement can be resolved by repeating the same enrollment or by verification. Keep the freeze active throughout and prevent operator DDL during enrollment and readback.

Use `crm-migrate --membership-baseline verify <tenant-uuid> <witness-uuid>` for recovery checks. Missing or different digests, missing triggers, an unexpected witness identity or an unavailable database produce an unsuccessful exit and a correlated diagnostic. Never use enrollment to admit a restored tenant with a missing witness baseline. Reenrollment after loss of the witness would require independently reestablishing trust. This command verifies the frozen membership and invite snapshot only. Admission to user traffic, later membership mutations, tenant status and staff bindings still require their own enforced recovery protocol.
