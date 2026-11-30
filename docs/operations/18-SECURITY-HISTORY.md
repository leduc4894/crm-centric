# Security writes and independent recovery evidence

The production authorization gate remains closed. A WAL segment can reach R2 after the client receives a successful database commit. The live PITR drill established that one selected restore point could be replayed. It did not establish which later security mutations had already been acknowledged. Recovery needs an independently retained record of that boundary.

## Receiver trust publication experiment

The unregistered ReceiverTrustWitness coordinator covers only the ordered receiver-trust snapshots. Its counterpart is a dedicated PostgreSQL database with its own [witness schema](../../infra/recovery/receiver-trust-witness.sql). The CRM database keeps its existing head, full history and tenant-scoped client ownership records. The witness keeps a stable stream UUID, revision, caller-supplied operation UUID, SHA-256 digest and a separate confirmation row. The witness stores no snapshot content. Preserve the approved exact bytes independently if they may be needed to repair a restore.

The trusted coordinator runs the following sequence for a specific stream and operation.

1. Validate the proposed snapshot and durably claim the next revision and its exact digest at the independent database. The previous revision must already be confirmed. The same operation can retry its own claim. A competing operation cannot occupy that revision.
2. Compare the pinned witness stream to CRM's head and contiguous history. Only the exact pending tail may be missing. Commit the existing CRM trust replacement with its expected revision and original operation UUID.
3. Reread the committed history. Verify revision, operation, content digest, recomputed hash of the snapshot bytes, and equality of the CRM head to the last history row. Only then ask the witness to commit the matching confirmation. The coordinator acknowledges only after witnessing a definite result and comparing the histories again.

A lost claim acknowledgement, interrupted CRM commit, or lost confirmation acknowledgement yields an unknown result with the original operation correlation. Retry with the same operation, revision and exact bytes. While a claim remains unresolved, ordinary history comparison refuses a match. An acknowledged retry only verifies the committed state; it cannot rewrite CRM to make an older restore appear current. Operator intervention is required if a reserved digest cannot be reconstructed or a conflicting CRM revision wins. Never delete a pending claim to resume writes.

A comparison is one observation of this stream. Independent databases take separate snapshots. A later mutation can invalidate the comparison immediately. The helper performs no state repair, issues no epoch and cannot authorize an action. Recovery must remain blocked while comparison and all other reconciliation are in progress.

### Role and deployment boundary

Install the witness schema only on a separately administered cluster. Its owner stays outside CRM and the ordinary coordinator role. The coordinator needs CONNECT, schema USAGE, SELECT on stream/claims/confirmations and EXECUTE only on trust_witness.record(uuid,bigint,uuid,bytea,boolean). It needs no table mutation or schema ownership grants. The dedicated coordinator is trusted to read the real committed CRM state before requesting confirmation. A party holding that coordinator credential can invoke the SQL function directly. The database cannot independently attest to another cluster's contents. For stronger separation, require an independently administered attestor that reads the authorized CRM source over a pinned, read-only identity before signing confirmation.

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
