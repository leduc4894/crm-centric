# Direct inbox payload protection Implementation Plan

> **For agentic workers:** Use superpowers:subagent-driven-development sequentially, one coding agent at a time. Resume the existing Wave 3 Plan 3 after these prerequisites are proven; preserve its dirty work and current branch.

**Goal:** Protect direct inbox payload and personal dedup identifiers with OpenBao-backed keys while retaining atomic PostgreSQL admission and recoverability.

**Architecture:** Transit encrypts payload with authenticated server-owned tenant, connection and inbox binding before a PostgreSQL admission transaction. A separate stable secret computes keyed dedup identities; PostgreSQL stores ciphertext, dedup tombstone, snapshot and work atomically. Retry, authority fences, retention and dispatch conform to the existing direct-event plan.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, pinned OpenBao Transit, existing direct secret/provider abstraction.

**Spec:** [Inbox protection design](../specs/2026-12-02-direct-inbox-protection-design.md); [inbound event plan](2026-12-02-direct-inbound-events.md).

## MVP policy decision — 2026-12-03

The user selected direct OpenBao integration without a broker or independent policy authority. Operators own configuration, audit and change control of least-privilege OpenBao policies; startup/path sampling cannot prove all effective permissions or enforce continuous least privilege and must not be represented as doing so. Preserve separate inbound/dedup/Transit identities, secret isolation, fail-closed provider errors, tenant binding, transaction fences and existing production release gates. Do not deploy as part of implementation. The earlier broker design is deferred, not the authority for this MVP. Resume the existing SDD task ledger and review each slice; preserve the dirty tree.

## Global Constraints

- Never persist plaintext event body or source/event ID, expose it in logs, or use an unkeyed dedup identity. Tenant from authenticated binding only.
- Key and app identities are separate from credential slots; never emit key material or OpenBao tokens. No production rollout; pinned OpenBao 2.7.3 only for isolated tests.
- 256 KiB maximum raw body; accepted event/work durable before 202, and old v1 remains unchanged. Test real PostgreSQL and OpenBao with RED/GREEN.
- Preserve open work and tombstones, historical decryption keys and restored backups; no irreversible key deletion or automatic dedup-key rotation.
- All security errors fail closed with reason token and correlation ID; do not claim security/acceptance until independently reviewed and tested.

## Review Focus

1. Wrong tenant/connection/inbox AAD must fail decrypt: Task 1 `Transit_binding_rejects_substitution`.
2. Rotation with authenticated data must preserve access: Task 1 `Transit_rotation_preserves_authenticated_binding`; Task 3 verifies compare-and-swap against concurrent changes.
3. Missing or replaced dedup key cannot silently lose duplicate detection: Task 2 `Dedup_key_missing_or_changed_fails_closed`.
4. Concurrent events with equal identity have exactly one receipt across provider outages: inbound Plan 3 Task 3 `Concurrent_duplicate_and_commit_unknown_preserve_one_work`.
5. Backups and open-work payload cannot be lost during key retirement: Task 3 `Restore_and_key_retirement_preserve_open_work`.

## Boundaries

`tests/Integration/DirectInboxTransitTests.cs` owns real-provider capability tests. `src/Platform.Infrastructure/Secrets/DirectInboxTransit.cs` owns bounded Transit encryption/decryption and associated data. `src/Platform.Infrastructure/Integrations/DirectInboxDedupKey.cs` owns HMAC identity, with provider-backed stable key and format. Inbound Plan 3 owns HTTP, database inbox/work and dispatch; this plan never publishes an endpoint by itself. Existing `DirectSecretStorageTests.cs`, `DatabaseRoleGrants.cs` and other dirty files must not be staged wholesale.

### Task 1: Verify and implement Transit boundary

**Consumes:** OpenBao fixture, authenticated server-owned GUIDs tenant/connection/inbox, raw payload. **Produces:** `DirectInboxTransit.EncryptAsync` and `DecryptAsync` with explicit authenticated metadata and fail-closed reason/result; no plaintext persistence.

- [ ] Add real OpenBao tests `Transit_binding_rejects_substitution`, `Transit_rotation_preserves_authenticated_binding`, and `Transit_denied_or_unavailable_fails_closed` using synthetic values, a dedicated AES-256-GCM Transit key and narrowly scoped identities. Test wrong tenant, connection, inbox and ciphertext; key rotate then decrypt and re-encrypt with same binding, and successful decrypt; modified binding fails. Run `dotnet test tests/Integration -c Release --filter FullyQualifiedName~DirectInboxTransitTests`; record RED due to missing boundary, and test pinned image exact behavior. Do not print tokens or plaintext.
- [ ] Implement minimal Transit adapter using supported `associated_data` field and bounded raw bytes; never drop AAD; rotation uses the reviewed decrypt-and-reencrypt procedure. Run same focused test GREEN. Pinned 2.7.3 rewrap with AAD returns 400; never use rewrap for these ciphertexts. Test rotation worker CAS and ACL separately in Task 3.
- [ ] Test app identities cannot manage/export keys or cross purpose, provider outage gives safe reason/correlation and log capture omits plaintext, keys and token; repeat GREEN. Commit only separable task files once reviewed.

### Task 2: Stable dedup key and lifecycle

**Consumes:** tenant/connection/source/event ID, separately provisioned secret key. **Produces:** `DirectInboxDedupKey.Compute` canonical domain-separated HMAC-SHA256 and versioned key identity, preserving equality over restart and restore.

- [ ] Add tests `Canonical_tuple_is_unambiguous_and_tenant_scoped`, `Dedup_key_missing_or_changed_fails_closed`, `Dedup_restart_and_restore_preserve_identity`; run focused RED. Bind a persistent non-secret key fingerprint/version in database and refuse changed or absent key before admission. Prevent per-process keys and silent key regeneration.
- [ ] Implement canonical length-delimited tuple, minimum 32-byte independently provisioned key through OpenBao and comparison against persisted fingerprint. Test provider outage, exact duplicate after payload purge, collisions across tenants and connections, and no logs of source/ID/key; run focused GREEN using PostgreSQL and OpenBao. Document that rotation requires a separately designed concurrency-safe migration; never delete key with extant tombstones.
- [ ] Commit only safely isolated changes after review. Carry actual interfaces into inbound Plan 3.

### Task 3: Integrate, retention and recovery

**Consumes:** Task 1 Transit and Task 2 dedup; inbound Plan 3 owns atomic inbox, snapshot, work and dispatch. **Produces:** ciphertext-only persistence and checked recovery/retention, without altering v1.

- [ ] Resume inbound Plan 3 Tasks 3–5 with its specified RED/GREEN HTTP, concurrency, fencing, tenant and outage tests; require no plaintext in database or logs and Transit failure never ACKs. `Restore_and_key_retirement_preserve_open_work` verifies paired database/OpenBao recovery, hold behavior and refusal to retire keys still needed by data or backup; record external drill separately if unavailable.
- [ ] Run focused contract, provider, PostgreSQL and release build commands; review migration downgrade fence, ACL, compare-and-swap rotation, secret redaction, and actual-base compatibility. Record all unresolved gates in dated handoff. No production deployment or P0 completion claim.
