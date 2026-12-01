# Wave 3 Plan 2 Task 8 focused recovery handoff

The user authorized isolated drills and local SDD commits on wave-3. The starting commit was efbd83b. Wait for the official OpenBao patch before any production adoption. [Design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md) and [plan](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md).

The recovery tests use two isolated TLS OpenBao servers for a forced restore across independently initialized Shamir keys. Original-source quorum restores access and a single original share leaves the target sealed. The stale-revocation case captures pg_dump and a Raft snapshot while an operation is active, then revokes its source binding and confirms the source revoke audit. It restores PostgreSQL in a fresh database on the isolated fixture cluster, confirms the stale active reference and readable KV operation in the restored stores, runs quarantine twice and checks a single audit plus denial through the application role. The subsequent operator confirmation uses the independently retained source audit as evidence. This drill assumes trusted operator custody and fenced workers. PostgreSQL roles are preserved by the fixture cluster. External journal replication and cluster-role recovery require separate evidence.

Changed files include the [offline SQL](../../infra/openbao/quarantine-restored-bindings.sql), [tests](../../tests/Integration/OpenBaoRecoveryTests.cs), the OpenBao and secret-store fixture helpers, [runbook](../operations/09-OPENBAO.md), branch handoff and acceptance reconciliation. No public schema or migration change. The offline script takes an exclusive binding lock and requires complete visibility with row security off. A failed transaction rolls back. A committed quarantine requires operator investigation or credential reissue. Reverting code does not undo a quarantine.

## Evidence

The first Release filter failed compilation on inaccessible fixture support. The first runnable four-case filter passed three, failed one on the absent quarantine script after recovering a stale active binding (83 seconds). The next four-case run reached successful quarantine/denial and then failed because the harness submitted two parameterized SQL commands as one prepared statement. The final harness issues the two commands in one transaction separately.

- `.local/ci-dotnet/dotnet test tests/Integration -c Release --no-restore --filter FullyQualifiedName~OpenBaoRecoveryTests` exited 0, 4/4 passed, zero skipped, 1m40s.
- `.local/ci-dotnet/dotnet test tests/Integration -c Release --no-build --no-restore --filter FullyQualifiedName~ImageEvidenceSecretTests` exited 0, 6/6 passed, zero skipped.
- `.venv/bin/python -m unittest discover -s tests/Contract -p test_operational_contract.py` exited 0, 3/3 passed.
- `.local/ci-dotnet/dotnet test tests/Integration -c Release --no-restore --no-build --filter 'FullyQualifiedName~OpenBaoServerTests|FullyQualifiedName~OpenBaoIdentityTests|FullyQualifiedName~SecretBindingTests|FullyQualifiedName~SecretProvisioningTests|FullyQualifiedName~SecretLifecycleTests|FullyQualifiedName~OpenBaoOperationsTests|FullyQualifiedName~ManifestSchemaTests|FullyQualifiedName~InstallationCatalogTests|FullyQualifiedName~InstallationSecurityTests'` exited 0, 53/53 passed, zero skipped, 7m09s. This aggregate started before the last changes confined to the recovery test itself.
- Post-run checks counted zero crm-bao containers and zero private fixture directories under /dev/shm. Branch and staged whitespace checks passed.

## Handoff

Local commit subject `test: drill isolated OpenBao and PostgreSQL credential recovery` contains this handoff and the scoped changes. The exact commit is recorded in the local SDD task report. Submit for independent review. No deployment, push, full suite, CI, host-loss restore, RPO/RTO, remote DemoModule E2E or P0 acceptance run. Discovery, signed challenge and cross-origin approval decisions still block Task 7. The existing security and compatibility dispositions remain open. Next steps are branch-wide independent review, public contract decisions and later acceptance drills.
