# Wave 3 Plan 2 installation reapproval

## Objective and status

On branch `wave-3`, Plan 2 implements the approved [ADR-022](../architecture/12-ADR-022-INSTALLATION-PROTOCOL-DRAFT.md) re-enable requirements using the existing conditional [installation PATCH and approvals contracts](../contracts/crm-api.openapi.yaml). The controller selected a successful PATCH from disabled to pending approval. The HTTP response carries the new ETag. Activation requires a newly provisioned and confirmed key, fresh grants and signed proof. The [prior rotation handoff](2026-12-01-wave-3-plan-2-rotation-handoff.md) and [operator handoff](2026-12-01-wave-3-plan-2-provision-cli-handoff.md) describe the adjacent protocols.

The API locks live publisher trust before the installation, checks the verified origin, revision, actor and snapshot, and authenticates the exact stored manifest and sidecar before committing. Reopening clears grants, approved hash and current proof. Old credential references stay revoked. Current-ETag replay preserves audit and revision. Revocation and uninstall fence concurrent reapproval. A recorded reapproval blocks downgrade of migration 410. See the [operator procedure](../operations/discovery-worker.md).

## Files and commits

The RED test is in `54f6f50`. Implementation and coverage are in `91ce5a5`. Changes cover InstallationReads, ApprovalVerifier, DatabaseRoleGrants, migration 410, InstallationReceiptTests, InstallationChallengeWorkerTests, MigrationTests, LocalBootstrapTests and the discovery worker runbook. The report is in the ignored SDD workspace under `2026-12-01-wave-3-plan-2-connections-openbao/adr-reactivation-report.md`.

## Verification

The local .NET SDK was on PATH. Tests used real Testcontainers PostgreSQL. Signed activation also exercised OpenBao and a controlled HTTPS receiver.

- Initial HTTP RED expected 200 and received 409. The corruption RED expected 503 and received 200 before the transactional signature check.
- `dotnet build src/Platform.Migrator -c Release --no-restore` succeeded.
- `dotnet test tests/Integration -c Release --no-restore --filter 'DisplayName~approvalDisable|DisplayName~approvalCorruption'` passed 5/5. Cases cover the role, tenant, If-Match, replay and fresh HTTP approval checks, concurrent revoke and uninstall, and corrupted signed evidence.
- `dotnet test tests/Integration -c Release --no-restore --filter 'FullyQualifiedName~Reapproval_requires'` passed 1/1 with a fresh OpenBao binding, signed HTTPS activation and an observed downgrade refusal that preserved audit history.
- An intermediate broader run exposed a text audit-field comparison and an out-of-date standalone migrator binary. After correcting the expression and rebuilding the migrator, migration, role and bootstrap checks passed 13/13 with `dotnet test tests/Integration -c Release --no-build --filter 'FullyQualifiedName~MigrationTests|FullyQualifiedName~RolePrivilegeTests|FullyQualifiedName~Bootstrap_is_idempotent_and_restricted'`.
- The combined Release run passed 18/18, zero skipped, in 2m25s with filter `DisplayName~approvalDisable|FullyQualifiedName~Reapproval_requires|FullyQualifiedName~MigrationTests|FullyQualifiedName~RolePrivilegeTests|FullyQualifiedName~Bootstrap_is_idempotent_and_restricted`. The later HTTP rollback and downgrade assertions passed in the focused reruns above.
- `git diff --cached --check` passed before the implementation commit.

## Release and next steps

No production deployment was performed. Full repository tests, real remote DemoModule E2E, deployment recovery and full restore drills were not exercised in this slice. Run wave-level acceptance in the authorized environment. Keep the official patched OpenBao release and consumer rollout gates in place. The HTTP fixture covers the public PATCH and approvals route. The separate OpenBao fixture exercises the same database transitions, fresh proof key and signed HTTPS receiver. End-to-end remote release acceptance remains open.
