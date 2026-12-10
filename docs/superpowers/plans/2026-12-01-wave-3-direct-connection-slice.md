# Wave 3 — Direct connection foundation

> **For agentic workers:** thực hiện SDD; một coding agent tại một thời điểm, test RED → GREEN và review từng lát. Không chạm các thay đổi dở dang không thuộc task.

**Goal:** Admin tạo và đọc connection cấu hình trực tiếp, không cần module manifest; bảo đảm tenant isolation và audit. Credential, inbound, mapping và outbound là các lát tiếp theo, chưa claim chức năng đó trong lát này.

**Architecture:** Connection là resource CRM tenant-scoped, mặc định draft; lưu tên/base URL và revision. DB enforcement tenant/RLS, API lấy tenant từ verified context; không thực hiện outbound request khi tạo. Không dùng installation/module table hoặc tự chuyển dữ liệu cũ. API additive `/api/v1/integrations/connections`, contract mới, v1 cũ giữ nguyên.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, OpenAPI 3.1/JSON Schema 2020-12, pinned client generators. **Spec:** [direct connections](../specs/2026-12-01-wave-3-direct-connections-design.md), [reuse inventory](../../engineering/21-wave-3-direct-connection-reuse.md).

## Constraints

- Chỉ tạo/read draft; không dựng UI giả, không làm credential hay nói endpoint đã được kiểm tra mạng. Tenant/identity từ verified membership, không từ body; role/quyền theo chuẩn repo, audit transaction, mọi failure reason/correlation. Không log secret.
- User muốn kết nối như n8n: không manifest/publisher/module challenge. Không xóa, overwrite hoặc commit phần thay đổi dở của task trước. Không reset hay đổi branch; OpenBao test-only đến khi image chính thức vá.
- Public contract additive; test consumer trước contract; nếu compatibility gate báo review/FAIL phải ghi nguyên kết quả. Chỉ commit file do task này tạo/sửa; full suite/CI ở wave exit. Security FAIL/deferred, P0/direct-connection E2E OPEN.

## Task 1 — create request consumer contract

Files: `tests/Contract/test_direct_connection.py`, `docs/contracts/direct-connection-create.schema.json`. Consumer xác nhận `{name,baseUrl}` hợp lệ không cần manifest; rejects tenantId/secret/script, URL non-HTTPS/userinfo/query/fragment và thiếu trường. RED khi schema chưa có; GREEN sau schema, test existing `test_contracts.py`. Đây chỉ là shape, không phải kiểm thử SSRF/runtime.

## Task 2 — OpenAPI và runtime integration (TDD)

Files: bổ sung contract vào `docs/contracts/crm-api.openapi.yaml`; tạo `src/Platform.Api/Integrations/DirectConnectionEndpoints.cs`, `src/Platform.Infrastructure/Integrations/DirectConnectionStore.cs`, additive migration riêng và `tests/Integration/DirectConnectionTests.cs`. Không sửa file đang dirty nếu không thể tách; nếu file buộc sửa, giữ nguyên và chỉ stage chính xác phần của task, không commit code dở của người khác.

- [ ] Đọc convention scope, transaction, audit, ETag và API paths hiện có; xác định consumer mới, schema/response và error mapping cụ thể trong test trước implementation. User có `integrations.install` và tenant-admin membership mới được tạo; đọc yêu cầu cùng scope và active membership. Tạo trả 201 với UUID, `state=draft`, version/ETag và Location; GET trả cùng tenant, tenant khác 404. Body chỉ name/baseUrl theo schema Task 1, không nhận tenant/secret.
- [ ] Thêm test contract cho POST và GET, old consumer không đổi; chạy RED vì operation chưa tồn tại. Thêm OpenAPI additive; regenerate SDK theo pinned tool, không chỉnh generated thủ công; contract tests GREEN.
- [ ] Thêm HTTP + PostgreSQL Testcontainers tests: 201/GET, A/B không đọc/sửa, thiếu scope/role 401/403, forged tenant body 400, sai URL 400, audit cùng commit và rollback khi audit lỗi; chứng minh không network request khi tạo. Chạy RED vì route/storage chưa có; không tính lỗi môi trường là RED.
- [ ] Thêm migration additive tenant FK, RLS FORCE, least grants, UUID, unique tenant/id và tenant-scoped transaction, draft state/version, atomic audit; không lưu secrets. Thêm API route và validation theo schema, JWT, tenant membership; không tin tenant body. Chạy focused tests GREEN, test migration up/down guard không xóa dữ liệu thật, tenant role tests và contract test liên quan.
- [ ] Chạy `python3 scripts/contracts/check.py` sau generation, `python3 scripts/contracts/compatibility.py --base-ref <actual-origin-main-sha>`; ghi kết quả gốc, không đổi REVIEW_REQUIRED thành PASS. Commit nhỏ và review spec/security độc lập.

## Task 3 — tiếp theo sau foundation

Viết plan riêng cho credential management và catalog, sau đó inbound durable, mapping/timeline, outbound, simulators và exit. Không suy diễn credential binding/SSRF an toàn từ create schema. Giữ accepted event/independent direct-connection E2E và restore gates OPEN cho đến khi được điều chỉnh hợp lệ và có bằng chứng.
