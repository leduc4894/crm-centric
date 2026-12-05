# Wave 3 Plan 2, Task 4

Task 4 implements credential provisioning and reconciliation across PostgreSQL and OpenBao on the user-authorized `wave-3` branch, starting from `9332625`. The user restricted the pinned OpenBao image to isolated testing until an official patch is available. See the [approved design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md) and [implementation plan](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md).

## Storage and recovery

The SecretOperations migration extends each credential binding with one optional provisioning operation. Existing bindings keep their state. A tenant-scoped unique operation ID identifies retries, PostgreSQL generates the secret reference, and the operation UUID string serves as the initial key ID. The management caller supplies its verified issuer, subject and tenant. SQL checks the tenant installation, active membership, management role and verified staff. The application has execute grants on the three operation functions. Populated operations block downgrade and require a forward fix.

The initial transaction records the pending binding, creation audit, payload authenticator and a 30-second fenced lease. A protected workload-supplied MAC key of at least 32 bytes must be stable across worker instances and restarts. Comparison includes the tenant and operation. Operations staff must preserve access to that key during recovery. Credential bytes live in OpenBao. A CAS zero write stores the operation ID beside the value. A fresh read must match the expected MAC, operation ID and KV version 1 before the second authorized transaction can activate the binding and audit it together. Neither database transaction encompasses an OpenBao call. The pending and reconcile states survive crashes. An authorized caller can reconcile a known operation without supplying the credential again. A missing value requires the original payload to resume. A revoked binding stays closed.

Implementation files are SecretOperations, DatabaseRoleGrants, ISecretStore, OpenBaoSecretStore, SecretBindingStore, SecretProvisioner and SecretReconciler. Tests are in SecretProvisioningTests and MigrationTests. The public API and webhook contract are unchanged.

## Verification

- Initial `dotnet test tests/Integration -c Release --no-restore --filter FullyQualifiedName~SecretProvisioningTests` failed 1/1 against real PostgreSQL and isolated OpenBao because the operation column was absent. Adding the five behavior tests then exposed the missing provisioning APIs at compile time.
- The initial integration run identified an unbounded fixture AppRole TTL, which the real identity client correctly rejected. The migration regression also detected the obsolete count of 18 migrations. Both fixtures now use the applicable values.
- Seven focused tests passed in 1 minute 31 seconds before strengthening the lost-response injection. Running `dotnet test tests/Integration -c Release --no-restore --filter FullyQualifiedName~WriteSucceededResponseLostReconcilesSameOperation` with the stronger injection failed 1/1 on a transport exception immediately after a successful real KV write. The service now records that uncertain outcome for reconciliation.
- Release build of CrmPlatform.sln passed with three existing CA1416 warnings in ImageEvidenceSecretTests.

The focused tests exercise both crash boundaries, transport response loss, stale workers, conflict after activation and before the first write, incorrect stored payload, mismatched ownership, audit rollback, scoped management access and cross-tenant isolation. The full solution suite and wave acceptance drills remain open. Task 5 covers rotation and revocation. Production remains gated on a patched image.

Implementation commit is `9e443c6`. The final `dotnet test tests/Integration -c Release --no-build --filter FullyQualifiedName~SecretProvisioningTests` passed 7/7 with zero skips in 1 minute 40 seconds. Staged whitespace validation passed before the implementation commit.

Final combined regression passed 29/29, zero skipped, in 4 minutes 26 seconds with `dotnet test tests/Integration -c Release --no-build --filter 'FullyQualifiedName~SecretProvisioningTests|FullyQualifiedName~SecretBindingTests|FullyQualifiedName~MigrationTests|FullyQualifiedName~OpenBaoIdentityTests|FullyQualifiedName~RolePrivilegeTests'`. No outstanding implementation edits. Next review Task 4 before the lifecycle slice.

## Review round 1

Review identified two gaps. A failed creation-audit transaction returned pending despite rolling back the intent. The concurrent retry test also accepted a stale overwrite because it checked only PostgreSQL after the stale writer finished. SecretProvisioner now reports failed for an uncommitted creation, the last confirmed state after a durable intent, and unknown with `PROVISION_COMMIT_UNKNOWN` when the database commit acknowledgment is lost. Callers retain the original payload and retry the same operation after failed or unknown results. Once COMMIT starts, the service waits for the database response independently of caller cancellation. No migration or public contract changed.

The strengthened concurrency test reads the actual KV document after both workers finish and checks version 1, operation ownership and fixed-time credential equality. A temporary local mutation removing CAS made the version assertion fail with 2. The creation-audit rollback test independently failed because the old implementation returned pending. The two-test RED filter failed 2/2. A PostgreSQL deferred trigger and test-only loopback reply gate then reproduced a lost commit acknowledgment. The original service returned pending instead of unknown, failing the third RED case. The temporary CAS mutation was removed before verification.

GREEN `dotnet test tests/Integration -c Release --no-restore --filter FullyQualifiedName~SecretProvisioningTests` passed 9/9 with zero skips in 2 minutes 6 seconds on real PostgreSQL and isolated OpenBao. Staged whitespace passed. Round 1 changes touch SecretProvisioner, SecretProvisioningTests and this handoff. The previous 29-test aggregate and wave drills were not rerun in this review round. Next submit the two fixes for re-review.
