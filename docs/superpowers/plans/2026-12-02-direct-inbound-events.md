# Direct inbound events Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans; work sequentially with one coding agent. Checkboxes track future work, not completed work.

**Goal:** Admit signed events for direct connections durably and expose a contact-independent workflow trigger without automatic contact creation.

**Architecture:** Versioned tenant catalog binds event schemas to a direct connection; HMAC verification binds the connection to the tenant. Atomic inbox/work persistence provides at-least-once delivery to a future workflow consumer, which chooses contact lookup/create and binds contact only after resolution.

**Tech Stack:** ASP.NET Core, PostgreSQL/Testcontainers, pinned JSON Schema/OpenAPI and existing secret-provider abstraction.

**Spec:** [Direct inbound events candidate](../specs/2026-12-02-direct-inbound-events-design.md); read [webhook v1](../../contracts/WEBHOOK-PROTOCOL.md), [ADR-023](../../architecture/13-ADR-023-DIRECT-CONNECTION-CREDENTIALS-DRAFT.md) and [contact ADR-021](../../architecture/11-ADR-021-CONTACT-UPSERT-IDENTITY-DRAFT.md) first.

## Global constraints

- No module/manifest/installation prerequisite; preserve v1 routes and existing dirty work. No production rollout, automatic contact create/merge, email-as-identity, workflow visual editor or P0 completion claim.
- JSON Schema pinned and no remote refs; maximum raw body 256 KiB; timestamp ±300 seconds; HMAC key 32 bytes; unique identity tenant/connection/source/id and same-body retry semantics as spec.
- Security errors redact secrets and personal data, contain reason token and correlation ID; tenant from authenticated binding only. Test integration using real PostgreSQL/Testcontainers, TDD RED then GREEN.
- Credentials and connection must be active for every admission; active catalog is required for a new identity only. Check existing identity first; key/connection state and new-event catalog/subscription revision are fenced atomically at commit. Workflow is Wave 4; absence of consumer preserves pending work.
- OpenBao official patch before production, security dependency/Semgrep FAIL/deferred. Existing AGENTS acceptance and old protocol remain open.

## Review focus

1. Header duplicates and exact raw bytes cannot bypass HMAC: Task 2 `Duplicate_headers_and_modified_raw_body_fail`.
2. Wrong tenant/key or disabled connection cannot reach tenant data: Task 2 `Foreign_key_and_disable_race_fail_closed`.
3. Concurrent duplicates and ambiguous commit do not lose or multiply work: Task 3 `Concurrent_duplicate_and_commit_unknown_preserve_one_work`.
4. Unknown email and missing workflow consumer cannot lose an accepted event or create contact: Task 4 `Unknown_email_and_offline_consumer_remain_recoverable`.
5. Contact email reuse must not redirect a stale mutation: Task 4 `Email_reuse_requires_id_and_version_revalidation` is a contract-boundary test; full Wave 4 behavior remains future work.

## Files and boundaries

The future changes below are proposed paths; follow existing project composition and migration conventions after inspection, and do not rewrite existing migrations. `docs/contracts/direct-event.schema.json`, `docs/contracts/crm-api.openapi.yaml`, `docs/contracts/WEBHOOK-PROTOCOL.md` (add linked direct protocol; leave v1 text), `docs/architecture/14-ADR-024-DIRECT-EVENTS-DRAFT.md`, `tests/Contract/test_direct_events.py` own wire contract and compatibility. `src/Platform.Infrastructure/Integrations/DirectEventCatalogStore.cs`, new forward migration under `src/Platform.Infrastructure/Persistence/Migrations/`, `src/Platform.Infrastructure/Persistence/DatabaseRoleGrants.cs` own catalog, inbox/work and permissions. `src/Platform.Infrastructure/Integrations/DirectEventVerifier.cs`, `DirectEventInboxStore.cs`, `DirectEventDispatch.cs` own verification, admission and durable dispatch respectively. API composition follows the existing direct connection endpoints. Integration tests are in `tests/Integration/DirectEventCatalogTests.cs`, `DirectEventIngressTests.cs`, `DirectEventDispatchTests.cs`. Do not edit independently dirty files without reconciling exact hunks first.

### Task 1: Contract, formal migration and catalog

**Interfaces:** New owner/admin operations `PUT /api/v1/integrations/connections/{id}/event-catalog/{version}` and `GET` at the same path, with the existing `integrations.install` authorization and active tenant membership; catalog entries contain `{source,type,schemaVersion,emailPointer,dataSchema}`, and version is the positive integer schemaVersion, unique across the connection catalog; one version identifies exactly one source/type entry. Immutable version collision is 409; concurrent replacement requires a new version. No secret in responses. Implementations expose `Task<CatalogEntry?> FindActiveAsync(Guid tenantId, Guid connectionId, string source, string type, int schemaVersion, CancellationToken ct)` and `Task<CatalogWriteResult> PutAsync(Guid tenantId, Guid connectionId, CatalogEntry entry, CancellationToken ct)`.

- [ ] Write contract/consumer tests `test_direct_envelope_requires_matching_id_and_version`, `test_catalog_rejects_remote_schema_refs_and_unsafe_pointer`, `test_legacy_webhook_schema_unchanged`; run `.venv/bin/python -m unittest discover -s tests/Contract -p 'test_direct_events.py' -v` and record RED.
- [ ] Add the candidate envelope, route, catalog schemas, explicit response/status models and separate SDK tag; add a formal ADR documenting v1 coexistence, old/new consumers and irreversible cutover fencing. Pin schema dialect, complexity/size limits and refs to local only in the contract before runtime. Re-run contract tests GREEN and `python3 scripts/contracts/compatibility.py --base-ref "$(git rev-parse origin/main)"`; record actual verdict, never call review-required PASS.
- [ ] Write PostgreSQL tests `Catalog_is_immutable_and_tenant_scoped`, `Catalog_rejects_foreign_connection_and_unauthorized_member`, `Catalog_disable_and_schema_limits_are_enforced`; run `dotnet test tests/Integration -c Release --filter FullyQualifiedName~DirectEventCatalogTests` RED. Implement authorized catalog endpoint/store, forward migration and restricted RLS/grants, then rerun GREEN.
- [ ] Regenerate/check pinned clients using repository scripts and run old/new consumer checks. Review contract/security and actual-base disposition before enabling route; commit only this task's files after checking staged diff.

### Task 2: Signed request verifier

**Interfaces:** `Task<DirectVerificationResult> VerifyAsync(DirectRequest request, CancellationToken ct)` receives method, exact path, raw headers/body and server clock; returns authenticated tenant/connection/key binding and raw bytes, or a safe reason/status. No contact lookup. Provider resolves only inbound direct credential references.

- [ ] Add `Known_signature_vector_and_tampering`, `Duplicate_headers_and_modified_raw_body_fail`, `Timestamp_boundaries_are_inclusive`, `Foreign_key_and_disable_race_fail_closed`, `Rotation_immediately_fences_old_key`, `Unknown_binding_and_wrong_mac_have_same_public_error`, `Route_target_must_be_exact`, `Provider_outage_returns_503`, `Body_size_and_content_type_are_enforced` to `DirectEventIngressTests.cs`. With synthetic fixtures only, assert ±300 accepted, ±301 rejected, duplicate header rejected, bit changes rejected, 256 KiB accepted/one byte larger rejected, wrong binding and wrong MAC have the same status/reason and public response shape; disabled/revoked or replaced key cannot admit after its fence; encoded and rewritten paths fail; provider outage returns 503 without ACK. Use different correlation IDs as permitted, and assert no tenant payload or secrets are exposed. Run `dotnet test tests/Integration -c Release --filter FullyQualifiedName~DirectEventIngressTests` RED.
- [ ] Implement `DirectEventVerifier.VerifyAsync` and restricted credential binding lookup; use raw bytes and constant-time comparison; return no secret/logged body. Re-run focused tests GREEN; commit isolated files.

### Task 3: Atomic authenticated intake

**Interfaces:** `Task<AdmissionResult> AdmitAsync(VerifiedDirectEvent input, CancellationToken ct)` returns `{InboxId, Status}` or conflict/unavailable; `VerifiedDirectEvent` carries authenticated tenant/connection, catalog version, envelope and exact raw bytes. API `POST /api/v1/integrations/direct-events` maps result to spec and generates safe correlation IDs.

- [ ] Add `Unknown_contact_event_is_accepted_without_mutation`, `Concurrent_duplicate_and_commit_unknown_preserve_one_work` (100 simultaneous calls, same inbox ID, one work item; fault after commit then retry), `Concurrent_same_id_different_bytes_or_version_has_one_winner`, `Duplicate_after_catalog_deactivation_returns_original_receipt`, `Admission_and_catalog_deactivation_serialize`, `Tombstone_duplicate_after_payload_purge_returns_original_receipt`, `Same_id_different_tenant_or_connection_is_independent`, `Spoofed_tenant_payload_cannot_select_tenant`, `Duplicate_json_properties_are_rejected_at_any_depth`, `Schema_and_header_id_mismatches_rejected`, `Database_outage_never_acknowledges` to ingress tests; run focused test command RED.
- [ ] Implement forward migration with tenant RLS, unique constraint and atomic inbox/work insert, restricted functions/grants; implement `DirectEventInboxStore.AdmitAsync` and API mapping, including a commit-time active credential/connection fence, identity lookup before catalog status, atomic snapshot and catalog/subscription revision fences. Store tombstone hash, schema version and receipt. For concurrent conflicting identities assert exactly one accepted event and one conflict, with no duplicated destination work. Return 202 only after confirmed commit; no contact writes. Rerun focused tests GREEN and run migration/role/tenant isolation regression filters. Commit isolated changes.

### Task 4: Durable raw trigger boundary

**Interfaces:** `Task<TriggerLease?> ClaimAsync(Guid tenantId, string workerId, TimeSpan lease, CancellationToken ct)` and `Task CompleteAsync(Guid tenantId, Guid inboxId, Guid workflowId, int workflowVersion, string leaseToken, CancellationToken ct)` on `DirectEventDispatch`; `Task<TriggerReceipt> AdmitAsync(Guid tenantId, Guid inboxId, Guid workflowId, int workflowVersion, CancellationToken ct)` on a future idempotent workflow adapter. No production adapter or workflow engine is implied by this slice; use a durable test adapter to prove the handshake.

- [ ] Add `Unknown_email_and_offline_consumer_remain_recoverable`, `Crash_after_downstream_admission_retries_without_duplicate_trigger`, `Multiple_workflows_same_version_complete_independently`, `No_subscription_is_durably_reviewable`, `Subscription_change_during_admission_snapshots_old_or_new_set`, `Subscription_change_after_admission_preserves_snapshot`, `Offline_destination_does_not_block_another`, `Expired_payload_replay_is_rejected_by_future_admin_boundary`, `Lease_expiry_and_disable_preserve_work`, `Email_reuse_requires_id_and_version_revalidation`, `Open_work_is_not_purged` to `DirectEventDispatchTests.cs`. Assert snapshot fan-out unique key `(tenant, inbox, workflow ID, version)`, a stable zero/multiple subscription snapshot under races, no false completion on crash/offline, and replay-expired behavior as a boundary test only (future operator API). The email reuse test verifies the boundary carries no asserted contact ID and points at ADR-021; it cannot prove the future workflow implementation. Run `dotnet test tests/Integration -c Release --filter FullyQualifiedName~DirectEventDispatchTests` RED.
- [ ] Implement durable subscription snapshots with revision fence, per-destination work and lease/claim/retry, and explicit durable downstream receipt before completing each destination; fail closed if adapter is absent. Preserve accepted work on disable/outage; separate inbox dedup from workflow contact re-entry. Re-run GREEN. Commit isolated files.

### Task 5: Exit evidence and handoff

- [ ] Run the focused contract and integration commands above, Release solution build, pinned SDK currentness and full suite appropriate for the wave. Record actual outputs and all failures; run concurrent duplicate, A/B tenant, offline/recovery and restore drills only when the required infrastructure exists.
- [ ] Review logs for leakage, schema/SDK/consumer diffs, migration rollback fencing, secret-provider failure, catalog activation/revocation and old webhook compatibility. Review actual-base compatibility and historical packaged consumer independently; no automatic acceptance of review-required. Update docs and dated handoff with precise commit/worktree and unresolved security, DemoModule E2E and P0 gates. No production deployment until official patched OpenBao and all deployment gates are satisfied.
