# Wave 3 — Kiểm kê reuse cho connection trực tiếp

Ngày 2026-12-01. So sánh branch `wave-3` HEAD `3c1911a` với baseline Plan 2 `307fbd1`. Đây là đánh giá đọc source sơ bộ, **không chứng minh code có thể cherry-pick, hoạt động độc lập hay đã tương thích thiết kế mới**. Working tree có thay đổi dở dang; không reset, xóa hoặc commit chúng. Xem [handoff](../handoff/2026-12-01-wave-3-direction-correction-handoff.md).

| Thành phần | Đánh giá | Điều kiện trước khi dùng |
|---|---|---|
| `src/Platform.Infrastructure/Integrations/EndpointPolicy.cs`, `EndpointPolicy.PrivateNetworks.cs`, test `InstallationSecurityTests.cs` | Ứng viên reuse cho SSRF/DNS/TLS/allowlist | File chính đang có sửa đổi chưa commit. Trích boundary trung lập connection, tách quy tắc manifest/install, review DNS/redirect/IP và chạy lại security test; IPv6 private hiện bị từ chối. |
| `src/Platform.Infrastructure/Secrets/ISecretStore.cs`, `OpenBaoIdentity.cs`, `OpenBaoSecretStore.cs`, `tests/Integration/OpenBao*` | Ứng viên reuse interface, TLS/AppRole và test OpenBao | `OpenBaoSecretStore` hiện scope theo tenant **và installation**, cần adapter/refactor sang verified connection; kiểm tra role grants, rotation/revoke, log và lifecycle. Image hiện tại chỉ test cô lập, production chờ upstream vá. |
| `SecretBindingStore.cs`, `SecretProvisioner.cs`, `SecretLifecycle.cs`, migrations integration | Có thuật toán và test tham khảo, không tái sử dụng nguyên trạng | API/SQL gắn installation, proof, publisher trust, current challenge và grants; phân tích từng invariant, migrate data/contract, không đổi tên cơ học rồi coi an toàn. Một số file và migration outbound đang sửa dở. |
| `InstallationStore`, `ManifestVerifier`, `ManifestSchemas`, `ApprovalVerifier`, `DiscoveryWorker`, `InstallationChallenge*`, publisher trust và module migrations | Module-specific | Không đưa vào prerequisite của luồng connection mới. Có thể giữ phục vụ consumer cũ khi migration cần, không xóa/vô hiệu hóa chưa có ADR và rollout. |
| `docs/contracts/crm-api.openapi.yaml`, `MODULE-CALLBACKS.md`, webhook/schema, generated SDK | Contract hiện hành, không phải UI connection mới | Đối chiếu actual-base, consumer và ADR; thêm versioned connection contract, không chỉnh generated thủ công; không coi module contract bị xóa vì roadmap. |
| `OutboundAccessToken`, `OutboundCredentialProbe`, `OutboundProofVerifier`, outbound migrations | Mixed, unfinished | Chứa OAuth và proof đặc thù module/receiver; review lại theo issuer/receiver thật. Các sửa đổi outbound chưa commit có test lỗi/không chạy; không dùng làm bằng chứng, giữ nguyên để audit. |
| `VerifiedTenantTransaction`, Contact/Timeline stores và tests từ trước `307fbd1` | Nền có thể tiếp tục | Giữ issuer/sub, tenant, RLS, ETag, audit; chạy regression tương ứng khi tích hợp. |
| Các fixtures signed manifest, module challenge, ADR-022 SDK | Evidence của luồng cũ | Không coi như test connection trực tiếp hay P0 mới. Không xóa trước khi chốt migration/consumer. |

## Trình tự an toàn

1. Giữ nguyên branch, stash và thay đổi chưa commit; lập baseline và liệt kê dependencies trước khi chuyển file nào.
2. Lập ADR/contract trực tiếp và ma trận old→new, bao gồm remote DemoModule gate còn bắt buộc theo AGENTS; không ghi đè acceptance cũ bằng tuyên bố không có evidence.
3. Viết plan theo vertical slice: connection/catalog → inbound durable → mapping/timeline → outbound → simulator → exit. Mỗi slice có test RED/GREEN, PostgreSQL thật, security và consumer liên quan.
4. Chỉ tích hợp phần reuse sau review, theo thay đổi nhỏ và kiểm thử; không cherry-pick mù các migration phụ thuộc installation/module. Full suite/CI và restore/remote E2E vẫn theo wave exit/release.
