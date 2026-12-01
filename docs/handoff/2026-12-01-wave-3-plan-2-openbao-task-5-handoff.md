# Wave 3 Plan 2, Task 5

The internal credential lifecycle slice starts at `e4f7585` on the authorized `wave-3` branch. It follows the [approved design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md), [Task 5](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md) and [webhook protocol v1](../contracts/WEBHOOK-PROTOCOL.md). The user approved the pinned OpenBao release for isolated tests only. Production awaits an official security patch.

## Changes and recovery decisions

SecretLifecycle and SecretProvisioner bind a rotation operation to its predecessor, installation, direction and tenant. Rotation reuses the fenced two-store provisioning protocol. The verified new binding becomes active in the same PostgreSQL transaction that starts the predecessor's 24-hour inbound overlap. Outbound predecessors expire locally at replacement. The internal read operation checks eligibility under a shared database row lock, verifies ownership, KV version and payload authenticator, then rechecks expiry. This slice has no resource-token or secret-value cache. External OAuth provider token invalidation still depends on the issuer.

CredentialLifecycle is a new forward migration. It adds lifecycle metadata, immutable predecessor linkage at the application privilege boundary, a tenant-scoped work-hold table, management functions, and operator recovery. It extends the existing inbound lookup with effective expiry and preserves the earlier binding-status contract. DatabaseRoleGrants restricts direct access to the new table. Creation and activation audit records identify each successor, whose durable predecessor records the rotation. Explicit revoke and operator recovery write their own audit records.

The application retains KV data and exposes cleanup eligibility only. A revoked binding becomes eligible after an operator reconciles both stores and any outstanding writes, and only while no work references it. Work producers must persist their hold with the accepted work. A future deletion worker must recheck eligibility and fence new holds in its deletion operation. A historical eligibility result gives no authorization for later deletion.

During database restore keep the instance isolated from clients and workers. Reconcile restored bindings against independently retained later revocation evidence. The migration-owner function `platform.recover_secret` requires tenant context, installation, reference and correlation ID. Unknown evidence quarantines the binding. Confirmed revocation records the tombstone and reconciliation timestamp. The application role receives no execute grant on that operator function. Reissue any uncertain credential through a new binding after operator review. The regression restores the database binding row from a pre-revocation copy against a real OpenBao value. Task 8 covers a real Raft snapshot. The full recovery drill remains a Wave 5 gate. Populated credential bindings block rollback to the earlier schema and require a forward fix.

Implementation files include SecretLifecycle, SecretProvisioner, the CredentialLifecycle migration and DatabaseRoleGrants. SecretLifecycleTests and SecretStoreIntegrationFixture share the real PostgreSQL and sealed/unsealed TLS OpenBao setup with SecretProvisioningTests. MigrationTests and SecretBindingTests track the new migration and tenant-protected table.

## Verification

The initial five-test Release filter failed at compile time with CS0246 for the missing lifecycle API. The first implemented lifecycle filter passed 5/5 in 70 seconds. Stricter recovery and cleanup tests then failed 2/2. One found immediate cleanup eligibility after revoke. The other uncovered a fixture assumption about temporary-table permission. The restore simulation now uses a migration-owner table in the disposable isolated database. The first combined run also exposed the older integration-schema assertion expecting two forced-RLS tables after the migration added a third.

The Release solution build passed with three existing CA1416 warnings in ImageEvidenceSecretTests. Full solution tests, DemoModule E2E, wave outage/restore drills, and production certification remain open. Next submit this slice for review and carry the operator isolation and recovery procedure into Tasks 6 and 8.

After the recovery changes, `dotnet test tests/Integration -c Release --no-build --filter FullyQualifiedName~SecretLifecycleTests` passed 5/5 with zero skipped in 69 seconds. The final combined verification also includes the strengthened cross-tenant revoke assertion.

Implementation commit is `06e59e9`. Final `dotnet test tests/Integration -c Release --no-build --filter 'FullyQualifiedName~SecretLifecycleTests|FullyQualifiedName~MigrationTests|FullyQualifiedName~SecretBindingTests|FullyQualifiedName~RolePrivilegeTests|FullyQualifiedName~SecretProvisioningTests'` passed 28/28, zero skipped, in 4 minutes 15 seconds. The preceding aggregate ran 27/28 before the forced-RLS test count was updated. Staged whitespace checks passed. No implementation edits remain outside the commit.

## Review round 1

Review found three defects. Short inbound keys passed initial provisioning and existing short keys were readable during overlap. A predecessor revoked during OpenBao I/O left its successor retrying activation. Replaying a rotation could report an expired successor as active.

The four new SecretLifecycleTests failed 4/4 on their intended assertions in 56 seconds. The review RED command used the Release integration filter `FullyQualifiedName~ProvisionRejectsShort|FullyQualifiedName~LegacyShort|FullyQualifiedName~LostPredecessor|FullyQualifiedName~RotationReplayReports`. The short legacy case seeded a MAC-valid database binding and real isolated KV value. The revocation interleaving completed a real KV write, committed predecessor revocation, then let provisioning verify and finish.

SecretProvisioner and SecretLifecycle now enforce the webhook v1 32-byte inbound minimum when accepting a payload, verifying stored bytes for recovery, and reading an existing secret. The new CredentialEligibility forward migration makes management reads report effective expiry and introduces a fenced predecessor check. The finalization transaction locks the predecessor through activation, or atomically quarantines the successor and records the specific reason and correlation ID in audit. An expired replay returns `CREDENTIAL_EXPIRED` without a reference. DatabaseRoleGrants and MigrationTests cover the new function and migration. Downgrade removes the function and restores the previous read definition. A rollback to old application code would lose these protections.

The same four-case filter passed 4/4 with zero skips in 53 seconds after the fix. The Release solution build passed with the three existing ImageEvidenceSecretTests CA1416 warnings.

Review implementation commit `0e18a89` passed `dotnet test tests/Integration -c Release --no-build --filter 'FullyQualifiedName~SecretLifecycleTests|FullyQualifiedName~SecretProvisioningTests|FullyQualifiedName~MigrationTests'` with 23/23 passed, zero skipped, in 4 minutes 26 seconds. Staged whitespace validation passed. Submit this commit for re-review.
