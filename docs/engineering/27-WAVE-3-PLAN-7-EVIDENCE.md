# Wave 3 Plan 7 evidence

Status: **IN PROGRESS**; neither Wave 3 exit nor P0 acceptance is established.

Baseline 2026-12-04: branch `wave-3`, source `e7d6e641a5d84d7f229c002196a4dab487acde18`; locally recorded `origin/main` is `dd5dca5720ee6ddea0dc005ccad2be6b93b151a6`. The actual target/base and remote state are **BASE_UNVERIFIED**; no fetch was performed. Pre-existing untracked Plan 5–7 plans and handoffs were preserved. The tracked workspace was clean at baseline. Previous results are tied to their original revisions in [Plan 5 evidence](24-WAVE-3-PLAN-5-EVIDENCE.md) and [Plan 6 evidence](26-WAVE-3-PLAN-6-EVIDENCE.md), not this candidate.

| Finding from Plans 1–6 | Plan 7 work | Status |
| --- | --- | --- |
| Actual-base compatibility and consumers | Task 5 | OPEN |
| Finite receiver dedup and uncertain sends | Task 2 | BLOCKED: [ADR-030 analysis](../architecture/20-ADR-030-FINITE-RECEIVER-FENCING-DRAFT.md); no verified receiver fence or restore continuity, existing fail-closed behavior retained |
| Independent review, remote E2E, restore, worker security | Task 6 | NOT RUN |
| Receiver crash and sender concurrency coverage | Task 3 | OPEN |
| Leap-second parity | Task 4 | OPEN |
| Direct onboarding and OpenBao production readiness | Tasks 1, 6 | Direct flow follows ADR-027; DemoModule and manifest installation are not prerequisites. Production review OPEN. |
| Evidence and comprehensive gates | Tasks 7, 8 | Full suite, hosted CI, production, remote E2E and restore NOT RUN |

User requested investigation and implementation of finite-retention retry only if its safety can be proved; an unproven protocol must remain blocked. Local fixture tests cannot prove permanent retention or production restore continuity.

## Execution in progress — 2026-12-04

- Source `d549bbce` clean archive: `/tmp/crm-plan5-dotnet/dotnet test <archive>/tests/Integration -c Release --filter 'FullyQualifiedName~DirectActionDeliveryTests|FullyQualifiedName~DirectActionSecurityTests|FullyQualifiedName~DirectActionClockFenceMigrationTests'`: PASS 16, fail 0, skip 0. Build emitted analyzer warnings. This archive preceded later test/document commits.
- Same archive, `dotnet test <archive>/tests/Integration -c Release --no-build --filter 'FullyQualifiedName~DirectEventEnvelopeTests'`: PASS 21, fail 0, skip 0. Existing tests cover offset crossing and invalid dates, not all exact Plan 7 cases.
- Before receiver characterization, `tests/Examples/run-local.sh`: PASS 43, fail 0. After adding the method/path conflict characterization, `.venv/bin/python -m unittest discover -s tests/Examples -p 'test_lms_receiver.py' -v`: PASS 18. The new characterization passed initially; it was not RED. It does not prove permanent retention or crash boundaries.
- Leap parity: initial missing helper produced an import error, not an assertion RED. Later malformed-entry tests produced two assertion failures before fixing the helper; rerun PASS 3. The real matching tables are characterization. The helper's fixture also rejects mismatches, invalid and duplicate dates. New parity test is in the contract discovery directory used by CI.
- `npm test --workspace @crm-centric/crm-web -- src/contacts/ContactShell.test.tsx` with pinned Node 24.22.2 and `LD_LIBRARY_PATH=/tmp/crm-contract-lib`: PASS 19. An earlier Node 26 run also passed 19 but is not pinned-toolchain evidence.
- Initial full contract discovery used default Node without `libatomic.so.1` and reported failures; full output and final result require review. A pinned-toolchain direct contract run and CI test discovery were started separately. Results are not assumed.

Remaining: complete Task 3 crash/restart and slow sender tests and any safe implementation; complete Task 4 exact date cases; run exact-candidate full suite and contract/SDK checks; obtain actual-base review and independent contract/security review; provide worker provisioning, hosted CI and remote E2E/restore evidence. Plan 7, Wave 3 exit, production release and P0 remain OPEN. No remote or hosted evidence is inferred from local tests.

### Additional results and unresolved gate

- Source through `698bdfcc`: `.venv/bin/python -m unittest discover -s tests/Examples -p 'test_lms_receiver.py' -v` PASS 20; process restart and SIGKILL at the three store/checkpoint commit boundaries are characterization tests (not RED). These finite scenarios cannot establish permanent retention or coordinated recovery.
- Pinned Node 24.22.2, SDK 10.0.403 and the local libatomic directory: `.venv/bin/python -m unittest discover -s tests/Contract -p 'test_direct*.py' -v` PASS 60 (run before later example-only test commits).
- Initial `.venv/bin/python -m unittest discover -s tests/Contract -v` without those environment settings: FAIL 17, skipped 8, total 210; log `/tmp/crm-plan7-contract.log`. Failing tests: `test_baseline_consumer_compile_failure_is_incompatible`, `test_bootstrap_baseline_uses_one_pinned_configuration_for_both_sides`, `test_generator_only_break_is_not_hidden`, `test_generator_only_removal_of_every_declaration_is_surface_incompatible`, `test_internal_path_item_ref_scope_change_requires_review`, `test_local_refs_can_be_compared_without_network`, `test_new_business_operation_with_security_metadata_is_additive`, `test_operation_id_rename_is_sdk_surface_incompatible`, `test_schema_validation_change_is_review_required_but_docs_are_not`, `test_security_scope_order_is_not_a_change`, `test_transitive_schema_ref_change_requires_review_and_hashes`, `test_unchanged_and_documentation_and_additive_are_compatible`, `test_breaking_crm_sdks_use_new_package_versions`, `test_actual_gate_is_read_only_and_rejects_tampering`, `test_changed_referenced_file_updates_provenance`, `test_check_rejects_nonlocal_ref_without_mutating_source`, `test_only_exact_candidate_base_mode_target_and_time_are_approved`. Do not assume all failures have one cause. A full pinned rerun and a focused compatibility reproduction were started; no result is recorded until each terminates.
- `.venv/bin/python -m unittest discover -s tests/CI -v`: FAIL, 202 tests, 2 failures and 1 error: `test_real_plan3_semantics_under_both_immutable_policies`, `test_mvp_missing_scanners_fail_and_keep_open_coverage`, `test_checked_in_profile_measures_empty_surface_restore`; log `/tmp/crm-plan7-ci.log`. Investigation and rerun remain open.
- The pinned full contract rerun and focused compatibility reproduction were interrupted (SIGTERM, exit 143); neither produced a final result. They need a complete rerun. A module-style focused attempt also failed to import `prerequisites`; discovery is the supported invocation.
