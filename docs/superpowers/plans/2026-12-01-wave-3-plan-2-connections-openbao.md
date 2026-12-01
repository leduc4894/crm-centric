# Wave 3 Plan 2 — Connections và OpenBao Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: dùng `superpowers:subagent-driven-development` theo từng task, một coding agent tại một thời điểm. Checkbox `- [ ]` theo dõi tiến độ.

**Goal:** Triển khai installation-backed connection/catalog và quản lý credential an toàn qua OpenBao, có kiểm thử focused trên PostgreSQL và OpenBao thật.

**Architecture:** Installation v1 là connection; immutable manifest snapshot quyết định grants và catalog. CRM giữ reference, OpenBao giữ secret; PostgreSQL lưu intent/binding, state machine và audit để reconcile các thao tác cross-store. OpenBao chạy node riêng trên Ubuntu/Docker; event ingestion và delivery worker vẫn thuộc Plan 3–5.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, OpenBao stable, Docker Compose, OpenAPI 3.1 và tooling contract đang pin.

**Spec:** [Plan 2 design](../specs/2026-12-01-wave-3-plan-2-openbao-design.md); [Wave 3 design](../specs/2026-12-01-wave-3-connections-events-design.md); [contract gate](../../engineering/19-wave-3-contract-decision-gate.md).

## Global Constraints

- Bắt đầu mỗi hành vi bằng test RED có ý nghĩa, xác nhận lỗi đúng nguyên nhân → GREEN → refactor; integration dùng PostgreSQL và OpenBao thật trong container cô lập, không external production.
- Manifest v2 URL flow, signature, trust, pinned descriptors/schema, challenge, approved scopes, v1 endpoint và tenant binding giữ nguyên. Không thay normative contract nếu chưa có diff được phép; breaking cần ADR, migration/rollback và consumer test. Nếu contract chưa đủ cụ thể, ghi blocker và làm phần độc lập.
- CRM Contact != Identity User; tenant chỉ từ verified context, tenant-bound query/mutation kiểm tra tenant; không nhận OpenBao path tùy ý từ client. Module ngoài API-only và độc lập.
- Credential inbound/outbound tách biệt; chỉ lưu `secret_ref` trong CRM; không secrets trong logs, traces, fixture, output, image hay repo. Secret test sinh ngẫu nhiên trong runtime; không dump container logs hoặc HTTP payload.
- Không external network call trong DB transaction; fail closed khi sealed, denied, TLS error, timeout, không fallback plaintext. Mọi error path đóng có reason token/correlation ID; bảo vệ SSRF ở từng lần connect và redirect.
- OpenBao không phải bằng chứng HA: một server mất làm hai dịch vụ gián đoạn. Manual Shamir unseal; không dùng root token cho CRM, dev mode hay auto-unseal key trên cùng host. Test snapshot/restore cô lập; Wave 5 sở hữu full DR.
- Test local focused mỗi task, bao gồm security liên quan; full suite và GitHub CI tại Plan 7. Security dependency/Semgrep FAIL/deferred theo user, không đổi verdict; actual-base lịch sử SECURITY_REVIEW_REQUIRED, Wave 2/P0 OPEN. Không push/deploy/merge.

## Review Focus

1. Tenant A biết reference của B → không read/write/revoke và không rò tồn tại (Task 3, 5).
2. OpenBao ghi thành công nhưng mất response hoặc CRM crash trước commit → retry không ghi đè, không active nhầm (Task 4).
3. Token hết hạn, SecretID đã dùng hoặc OpenBao sealed sau reboot → không dùng stale token/secret, báo trạng thái và operator recovery (Task 2, 6).
4. DNS đổi sau approval hoặc redirect đến IP cấm → không kết nối đích cấm, kể cả TOCTOU (Task 7).
5. Restore snapshot cũ hơn revoke hoặc cleanup gặp credential đang dùng → không tái kích hoạt và không xóa work còn cần (Task 5, 8).

## File map và verification

- `infra/compose/images.lock.env`, `infra/openbao/` và `tests/Integration/Fixtures/OpenBaoFixture.cs`: pinned image, TLS, Raft và test service, không secret thật.
- `src/Platform.Infrastructure/Secrets/`: client, identity, opaque references và state machine; `src/Platform.Infrastructure/Persistence/Migrations/`: tables, RLS và grants; API chỉ lộ contract v1 đã có.
- `src/Platform.Infrastructure/Integrations/` và `src/Platform.Api/`: manifest, egress, installation/catalog và authorization; các đường dẫn file cụ thể xác định trong từng task.
- `tests/Integration/*Tests.cs`: PostgreSQL/OpenBao Testcontainers; `docs/operations/09-OPENBAO.md`: operator runbook và recovery.
- Lệnh focused chung: `dotnet test tests/Integration/Integration.csproj --filter 'FullyQualifiedName~<ClassName>' --no-restore`; chạy restore lock đúng quy trình repo trước nếu cần. Mỗi task thay `<ClassName>` bằng tên lớp cụ thể, yêu cầu exit 0 và không có test skipped. RED phải do assertion thiếu behavior, không tính lỗi Docker, import hay build.

## Task 1: Pin OpenBao và fixture server thực

**Files:** modify `infra/compose/images.lock.env`; create `infra/openbao/openbao.hcl`, `tests/Integration/Fixtures/OpenBaoFixture.cs`, `tests/Integration/OpenBaoServerTests.cs`.
**Produces:** `OpenBaoFixture` tạo server Raft TLS độc lập với secret/key sinh trong bộ nhớ; expose client URL/CA và thao tác test init, seal/unseal, snapshot; không ghi credential vào log. Không dùng dev mode.

- [ ] So sánh [release chính thức](https://github.com/openbao/openbao/releases) và support policy tại thời điểm thực thi; candidate 2.7.3 được ghi nhận 2026-12-01, verify publisher, architecture và manifest digest thực tế; pin chính xác tag+digest, không đoán digest hoặc dùng latest. Nếu không xác minh được dừng phần phụ thuộc.
- [ ] Viết `OpenBaoServerTests.SealedServerRejectsSecretReadUntilUnsealed`: init server TLS, assert sealed từ chối read, unseal bằng test shares rồi KV v2 read/write thành công; chạy filter `FullyQualifiedName~OpenBaoServerTests`, RED vì fixture chưa có.
- [ ] Implement fixture, Raft volume tạm và TLS, cleanup container/volume; xóa an toàn dữ liệu test; chạy lại filter, PASS. Assert test certificate sai bị từ chối. Cập nhật dependency lock nếu thực sự cần.
- [ ] Commit riêng file đã thay đổi và ghi kết quả RED/GREEN, image digest; không commit credentials.

## Task 2: Workload identity và client secret store

**Files:** create `src/Platform.Infrastructure/Secrets/ISecretStore.cs`, `OpenBaoSecretStore.cs`, `OpenBaoIdentity.cs`, `tests/Integration/OpenBaoIdentityTests.cs`.
**Consumes:** Task 1 fixture. **Produces:** `ISecretStore.ReadAsync(SecretReference reference, CancellationToken ct)`, `WriteAsync(SecretReference reference, ReadOnlyMemory<byte> value, CancellationToken ct)`, `RevokeAsync(SecretReference reference, CancellationToken ct)`; `SecretReference` là opaque server-generated UUID, không phải path do caller cung cấp. Mỗi return thể hiện success/not-found/denied/unavailable mà không chứa token trong lỗi.

- [ ] Viết test `AppRolePolicyDeniesOtherWorkload`, `ExpiredTokenRequiresReauthentication`, `SealedOrWrongCaFailsClosed`, `ExpiredOrUsedWrappedSecretIdRequiresOperator`: policy path riêng và TTL test ngắn; không root token tại client; log capture không chứa secret/token. Chạy filter `FullyQualifiedName~OpenBaoIdentityTests`, RED.
- [ ] Implement AppRole bounded TTL và renewal, response-wrap validation exact creation path, không tự ghi SecretID vào DB; lỗi reissue đưa state operator-required. Production defaults: token TTL 15 phút, max TTL 1 giờ; wrapped SecretID TTL 5 phút, một lần unwrap, SecretID một lần dùng; sau restart/reauth thất bại operator cấp lại qua kênh bảo mật. Không giả định auto recovery khi SecretID đã dùng. Không cache secret.
- [ ] Chạy filter trên → PASS; test CA sai, expired, denied và sealed có reason/correlation không lộ secret; commit task.

## Task 3: Tenant-bound installation và secret binding

**Files:** create `src/Platform.Infrastructure/Persistence/Migrations/20261201010000_IntegrationBindings.cs`, `src/Platform.Infrastructure/Secrets/SecretBindingStore.cs`, `tests/Integration/SecretBindingTests.cs`; update `DatabaseRoleGrants.cs` theo model repo.
**Consumes:** Task 2 `SecretReference`. **Produces:** binding unique `(tenant, installation, direction, key_id)` và unique `(installation,key_id)` cho inbound pre-auth lookup; chỉ restricted auth lookup trả binding tối thiểu, không global bypass.

- [ ] Viết test `TenantCannotReadOrMutateOtherTenantReference`, `PreAuthLookupReturnsOnlyBoundFields`, `DuplicateKeyAndDirectionAreRejected`, `SpoofedReferenceDoesNotRevealExistence`; query bằng app role và transaction-local tenant trên PostgreSQL thật. Chạy `FullyQualifiedName~SecretBindingTests` → RED.
- [ ] Thêm additive migration, RLS FORCE và grants, tenant foreign keys/unique DB constraints; `SecretBindingStore` chỉ nhận verified tenant, server tạo opaque reference. Audit transaction cùng mutation. Không lưu credential bytes.
- [ ] Chạy filter → PASS; kiểm tra rollback migration trên database fixture không phá dữ liệu cũ; commit.

## Task 4: Cross-store provisioning và reconciliation

**Files:** create `src/Platform.Infrastructure/Secrets/SecretProvisioner.cs`, `SecretReconciler.cs`, `tests/Integration/SecretProvisioningTests.cs`; migration kế tiếp `20261201011000_SecretOperations.cs`.
**Consumes:** Tasks 2–3. **Produces:** `ProvisionAsync(tenantId, installationId, direction, operationId, secret, ct)` trả pending/active/conflict; stable operation ID và reference; trạng thái persisted `pending`, `active`, `reconcile`, `revoked`.

- [ ] Viết `CrashBeforeWriteLeavesPending`, `WriteSucceededResponseLostReconcilesSameOperation`, `ConcurrentRetriesDoNotOverwrite`, `CrashAfterWriteBeforeDbCommitRecovers`, `UnownedSecretNeverActivated`. Inject lỗi tại ranh giới và dùng hai instance; assert một binding/operation, DB không active khi secret không xác minh; filter `FullyQualifiedName~SecretProvisioningTests` → RED.
- [ ] Implement DB intent transaction → OpenBao write/read-back với CAS và metadata operation ID → DB tenant transaction activation/audit; không gọi OpenBao trong transaction. Khi kết quả không rõ, giữ `reconcile`, lease DB với fencing; không xóa reference active, không log secret. Cùng operation ID khác payload trả conflict; so sánh an toàn không ghi secret/hash có thể brute-force vào log.
- [ ] Chạy filter → PASS, bao gồm worker lease expiry và ownership check; commit.

## Task 5: Rotation, revoke và credential recovery

**Files:** create `src/Platform.Infrastructure/Secrets/SecretLifecycle.cs`, `tests/Integration/SecretLifecycleTests.cs`.
**Consumes:** Tasks 2–4. **Produces:** rotate/revoke API nội bộ tenant-bound, version mới immutable; v1 overlap theo `docs/contracts/WEBHOOK-PROTOCOL.md`.

- [ ] Viết `RotationAcceptsOnlyBoundedV1Overlap`, `RevokedReferenceCannotBeReadAfterRevocation`, `OtherTenantCannotRotate`, `OpenWorkPreventsCleanup`, `OldBackupCannotReactivateRevokedVersion` trên PG + OpenBao; filter `FullyQualifiedName~SecretLifecycleTests` → RED.
- [ ] Implement state/version transitions và audit; DB local deny trước secret read, version expiry theo v1, invalidate token/cache nếu có; external OAuth revoke không giả định issuer tức thời. Cleanup chỉ khi không active, không open work và reconciliation hoàn tất; unknown restore → quarantine/operator.
- [ ] Chạy filter → PASS; commit. Event verifier/runtime đầy đủ vẫn Plan 3, test tại đây chỉ pin eligibility/binding.

## Task 6: Compose và operator runbook

**Files:** modify `compose.yaml`, `infra/compose/images.lock.env`; create `infra/openbao/`, `tests/Integration/Compose/OpenBaoOperationsTests.cs`, `docs/operations/09-OPENBAO.md`.
**Consumes:** Tasks 1–2; runbook mô tả thủ công không đưa secrets vào shell history, env, logs hoặc args.

- [ ] Viết `RestartIsSealedUntilOperatorUnseals`, `ApplicationWithoutBootstrapIsNotReady`, `ExpiredSecretIdRequiresReissue`, `NoSecretInImageOrLogs`: fixture cô lập, không thay stack production. Filter `FullyQualifiedName~OpenBaoOperationsTests` → RED.
- [ ] Thêm container pin digest, volume riêng, TLS, network, health monitoring; tách readiness integration khỏi liveness và không mở admin port public. Runbook mô tả offline shares, operator unseal, AppRole wrapped reissue, least privilege, audit, backup và khôi phục; không tự sinh khóa production hoặc tự unseal.
- [ ] Chạy filter → PASS; ghi giới hạn single host và startup manual; commit.

## Task 7: Manifest trust, endpoint policy và catalog v1

**Files:** create `src/Platform.Infrastructure/Integrations/ManifestVerifier.cs`, `EndpointPolicy.cs`, `InstallationStore.cs`, `tests/Integration/InstallationSecurityTests.cs`, `tests/Integration/InstallationCatalogTests.cs`; update `src/Platform.Api/` routes theo OpenAPI hiện có và migration kế tiếp.
**Consumes:** Tasks 3–5; contract `docs/contracts/MODULE-CALLBACKS.md`, `module-manifest.schema.json`, OpenAPI `/api/v1/integrations/installations` và approvals. **Produces:** persisted installation snapshot, approval hash/scopes, pinned catalog read tenant-scoped.

- [ ] Trước code, đối chiếu từng operation/schema hiện hành với test consumer; nếu thiếu behavior phải thay public contract, áp dụng gate/ADR/migration/approval, dừng phần đó nếu chưa được duyệt. Không làm giả contract.
- [ ] Viết `BadPublisherSignatureRejected`, `ManifestHashAndScopesPinned`, `ApprovalRaceRejectsStaleSnapshot`, `DnsRebindAndForbiddenRedirectNeverConnect`, `CatalogIsTenantScopedAndSnapshotImmutable`, `DisabledInstallationHasNoActiveCapabilities`; dùng synthetic signed manifest, controlled DNS/HTTP và PG. Chạy filters `FullyQualifiedName~InstallationSecurityTests` và `FullyQualifiedName~InstallationCatalogTests` → RED.
- [ ] Implement v1 signature/trust/challenge, pinned schema hashes và least grants; kiểm tra DNS ngay trước kết nối và khóa địa chỉ kết nối với TLS hostname, validate từng redirect; persist snapshot và audit, không chạy plugin code. Source/approval/SSRF tuân normative docs, không tự đơn giản hóa.
- [ ] Chạy hai filters → PASS; chạy consumer contract liên quan và `python3 scripts/contracts/check.py` nếu đổi OpenAPI/generated; với diff chạy compatibility actual-base và báo nguyên verdict; commit.

## Task 8: Focused restore và exit evidence

**Files:** create `tests/Integration/OpenBaoRecoveryTests.cs`; update `docs/operations/09-OPENBAO.md`, `docs/handoff/2026-12-01-wave-3-branch-handoff.md` và acceptance evidence.
**Consumes:** Tasks 1–7.

- [ ] Viết `SnapshotRestoreRequiresUnsealAndRetainsReferences`, `RestoreBeforeRevocationQuarantinesCredential`, `LostUnlockMaterialFailsClosed`, `SecretStoreUnavailableDoesNotExposeSecrets`; OpenBao và PG test cô lập, snapshot bảo vệ. Chạy `FullyQualifiedName~OpenBaoRecoveryTests` → RED.
- [ ] Implement recovery coordinator/runbook và có test chứng minh reconciliation với DB/revoke journal; nếu journal không đủ chứng minh revoke sau snapshot, mọi binding liên quan phải quarantine chờ operator, không tự kích hoạt. Dùng supported Raft snapshot, không chép live volume.
- [ ] Chạy filter → PASS; chạy lại mỗi filter Task 1–7 một lần, contract/security focused liên quan, `git diff --check`. Ghi lệnh, exit, số tests và các gate NOT RUN. Không gọi full suite hoặc CI; không claim Wave 3/P0/DR PASS. Cập nhật handoff, commit nhỏ và review toàn branch.
