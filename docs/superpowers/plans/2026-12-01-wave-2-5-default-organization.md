# Wave 2.5 — Default Organization Implementation Plan

> **For agentic workers:** REQUIRED SUB-SILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax. Một coding agent tại một thời điểm theo AGENTS.md.

**Goal:** Người có membership hợp lệ vào CRM/contact sau đăng nhập mà không phải chọn tenant, đồng thời giữ nguyên tenant isolation và dữ liệu hiện có.

**Architecture:** Operator chỉ định UUID của tenant đã tồn tại trong cấu hình API. Một endpoint có xác thực trả tenant mặc định chỉ sau khi dùng server-side membership/staff validation; mọi API contact vẫn kiểm tra tenant và quyền riêng. React dùng endpoint này để tự chọn tenant theo phiên, bỏ tenant picker trong luồng bình thường. Không thêm bootstrap tự động hoặc chọn tenant đầu tiên.

**Tech Stack:** .NET 10, ASP.NET Core, PostgreSQL/Testcontainers, OIDC, React/Vite/Vitest, Playwright, OpenAPI và generated SDK hiện có.

**Spec:** [Wave 2.5 design](../specs/2026-12-01-wave-2-5-default-organization-design.md); [roadmap](../../roadmap/01-BACKLOG.md); [Wave 2 exit](../../engineering/16-WAVE-2-EXIT-VERIFICATION.md).

## Global Constraints

- Trước code xác minh work order/authorization, trạng thái Wave 2 và các acceptance còn OPEN; security FAIL/deferred không phải PASS. Không coi spec/plan là miễn AGENTS.md.
- TDD RED → GREEN → refactor; integration dùng PostgreSQL thật/Testcontainers. Chỉ chạy test liên quan local; full suite trên GitHub CI ở exit khi được phép, không chạy full suite local hay tắt gate.
- Tenant là boundary bảo mật: giữ `tenant_id`, RLS/FORCE, staff binding, membership, RBAC, audit, contact ETag và API hiện có. Không tin tenant từ request để cấp quyền; không tự cấp owner/membership, tự tạo tenant hay chuyển/gộp dữ liệu.
- Chỉ explicit operator configuration `DefaultOrganization:TenantId`, UUID canonical lowercase `D`, nonempty/nonzero; thiếu/sai fail closed. Chọn tenant này, không chọn active tenant đầu tiên. Config là deployment-controlled, không phải credential.
- Contract-first; endpoint mới phải cập nhật OpenAPI và SDK theo generator, kiểm actual-base compatibility và consumer tests. Nếu phát sinh breaking diff, dừng cho ADR, migration và consumer review; không sửa generated bằng tay.
- Không xóa hoặc merge `wave-3-reserve`/stash; không log secrets/PII. Lỗi có reason token và correlation ID. Mọi acceptance, security và P0 chỉ ghi theo evidence thực.

## Review Focus

1. Default ở ngoài trang membership đầu tiên hoặc user có nhiều tenants: chọn đúng ID cấu hình hoặc từ chối; không dựa vào thứ tự (Task 2).
2. Tenant không tồn tại/suspended, membership bị revoke hoặc staff binding không hợp lệ: không lộ tồn tại và không trả ID cho user không được phép (Tasks 1–2).
3. Logout/đổi identity/token khi request cũ hoàn tất: không phục hồi tenant hay contact cache cũ (Task 3).
4. Config thay đổi giữa requests, thiếu/sai hoặc storage lỗi: fail closed và không fallback tenant khác (Tasks 1–3).
5. Owner/agent/operator có permissions khác nhau, giả header và stale session: endpoint không nới quyền các contact mutation (Tasks 2, 4).

## File map và interfaces

- `src/Platform.Api/Identity/DefaultOrganizationOptions.cs`: parse `IConfiguration`, public static `Guid Parse(IConfiguration configuration)`; canonical lowercase UUID, reject missing, malformed và `Guid.Empty`, không log value.
- `src/Platform.Api/Identity/DefaultOrganizationEndpoints.cs`: `MapDefaultOrganizationEndpoint(IEndpointRouteBuilder endpoints)`, `GET /api/v1/organization/default` authenticated, không nhận tenant body/header để chọn tenant. Thành công `200 {"id":"<uuid>","name":"...","status":"active"}`; `401` chưa xác thực, `403 TENANT_ACCESS_DENIED` cho tenant/membership/staff không hợp lệ; config thiếu/sai `503 DEFAULT_ORGANIZATION_CONFIGURATION_INVALID`, DB unavailable `503 IDENTITY_STORE_UNAVAILABLE`. Problem có correlation ID và `Cache-Control: no-store` cho mọi response. Contract test chốt error không rò tồn tại; use-time API vẫn kiểm quyền.
- `src/Platform.Infrastructure/Identity/`: lookup hẹp theo configured ID, issuer/sub đã xác thực, chạy verified tenant transaction và staff check; không liệt kê tenant toàn cục hay cấp BYPASSRLS. Dùng path authorization hiện có hoặc refactor an toàn, không giả mạo header trên request bên ngoài; xác định role semantics cho mọi active membership.
- `docs/contracts/crm-api.openapi.yaml`, SDK generated, `tests/Contract/test_default_organization.py`; `tests/Integration/DefaultOrganizationTests.cs`; `apps/crm-web/src/tenant/TenantProvider.tsx`, `TenantPicker.tsx`, `tenantClient.ts` và tests; browser tests `apps/crm-web/tests/e2e/`.
- `docs/operations/` runbook mới cho lựa chọn/configuration, existing tenant inventory và rollback. Không commit thực UUID hoặc dữ liệu khách hàng.

## Task 0: Preflight và provisioning

**Files:** handoff, runbook dự thảo; đọc `TenantEndpoints.cs`, `TenantAuthorization.cs`, `VerifiedTenantTransaction.cs`, OIDC/config và actual migration/roles.

- [ ] Ghi branch/SHA/worktree, authorization và exit Wave 2 hiện hành; bảo toàn các thay đổi người dùng. Xác minh quyền tiến hành Wave 2.5 theo work order; nếu chưa rõ/thiếu, dừng trước implementation và ghi blocker, không suy diễn security waiver.
- [ ] Xác nhận existing `POST /api/v1/tenants` yêu cầu `platform.tenants.create`, tạo owner từ verified issuer/sub và audit; kiểm tra flow provisioning thực tế, không lấy local DB bootstrap làm bằng chứng. Operator chọn tenant ID hiện có sau inventory; môi trường mới dùng flow này với principal được cấp quyền. Nếu chưa thể provision an toàn, mô tả blocker; không tạo privileged shortcut.
- [ ] Ghi phương án cấu hình API, xác thực tên và status trong RLS, xử lý config thay đổi/restart, rollback, config distribution và kiểm tra migration. Task này không tạo tenant thật hoặc sửa dữ liệu.

## Task 1: Contract và cấu hình

**Files:** `docs/contracts/crm-api.openapi.yaml`, `tests/Contract/test_default_organization.py`, `src/Platform.Api/Identity/DefaultOrganizationOptions.cs`, `tests/Integration/DefaultOrganizationTests.cs`, generated SDK nếu cần.

**Consumes:** Task 0. **Produces:** cấu hình parse và contract endpoint như File map; contract additive, không thay operation hiện có.

- [ ] Viết contract test: authenticated GET, 200 đúng schema tenant active, 401/403/503 Problem và no-store; không có input tenant selector. Viết test `DefaultOrganizationOptions.Parse` cho lowercase canonical UUID, missing, empty, all-zero, uppercase, braces và whitespace; chỉ UUID canonical hợp lệ được nhận.
- [ ] Chạy `python3 -m unittest discover -s tests/Contract -p 'test_default_organization.py' -v` và `dotnet test tests/Integration/Integration.csproj --filter 'FullyQualifiedName~DefaultOrganizationTests'`; ghi RED tương ứng absent endpoint/options.
- [ ] Thêm contract và options; config chỉ đọc server-side, không phát ID công khai. Nếu config không hợp lệ endpoint trả 503 theo mapping; process logging không in giá trị. Không đổi hành vi startup các endpoint khác; ghi nhận trạng thái cấu hình trong runbook. Generate SDK bằng tool repo.
- [ ] Rerun focused tests phần options/contract PASS; `python3 scripts/contracts/check.py` và consumer test tương ứng, actual-base compatibility theo quy trình repo. Ghi PASS/FAIL/skip và không gọi reviewed-breaking là compatible. Commit contract/options/tests/generated artifacts.

## Task 2: Endpoint membership và isolation

**Files:** `DefaultOrganizationEndpoints.cs`, `Program.cs`, phần lookup cần thiết trong `src/Platform.Infrastructure/Identity/`, `tests/Integration/DefaultOrganizationTests.cs`.

**Consumes:** Task 1 config/contract, verified staff + membership runtime. **Produces:** authenticated default tenant response; không phụ thuộc số trang tenant.

- [ ] Viết PostgreSQL tests: default có active owner/admin/agent/operator được 200 theo membership hợp lệ; anonymous 401; principal chỉ thuộc tenant khác, staff chưa verified, membership revoked/suspended, tenant suspended hoặc nonexistent đều 403 cùng reason/response shape; không trả tên/ID, no-store. Test default ở sau hơn 20 tenant và có tenant khác đầu danh sách. Wrong audience/token bị từ chối; không response success từ fake header/body.
- [ ] Viết tests config missing/malformed/nonzero và DB unavailable trả đúng Problem/correlation, không fallback; đồng thời revoke và lookup không trả tenant khi authorization đã bị revoke trước khi response được xác định. Truy cập contact sau revoke vẫn bị backend từ chối; verify app role/RLS/pool reuse.
- [ ] `dotnet test tests/Integration/Integration.csproj --filter 'FullyQualifiedName~DefaultOrganizationTests'` RED; implement endpoint sử dụng configured ID + verified issuer/sub, transaction/locks và staff/membership/tenant active; chỉ query name/status sau authorization. Không reuse permission `TeamManage` nếu làm sai lệch quyền role khác; thêm membership-only check với cùng security invariants. Không để lỗi DB thành 403.
- [ ] Rerun focused tests PASS, kể cả tenant isolation và auth regressions ảnh hưởng. Ghi kết quả/role thực; commit code/tests.

## Task 3: Tự chọn trên giao diện

**Files:** `apps/crm-web/src/tenant/tenantClient.ts`, `TenantProvider.tsx`, `TenantPicker.tsx`, `App.tsx`, `ContactShell.tsx` và test cùng thư mục.

**Consumes:** Task 2 endpoint. **Produces:** `selectedTenantId` chỉ từ response đã xác thực của phiên/token hiện tại; sign-in/sign-out và trạng thái lỗi vẫn có.

- [ ] Viết Vitest: authenticated response active tự chọn đúng ID; 401 invalidate đúng phiên, 403 thông báo không có quyền, 503 config/network có retry, malformed response không chọn. Không hiển thị tenant selector; giữ sign-in/out và loading accessibility. Kiểm thử logout, đổi user/token, response cũ đến trễ và retry không làm lộ contact/cache/draft cũ; không tự chọn tenant khác.
- [ ] Chạy `npm run test -w apps/crm-web -- --run src/tenant/TenantProvider.test.tsx` và test UI liên quan: ghi RED. Implement typed client với timeout/abort/no credentials trong URL, validate response, correlation an toàn; provider invalidates state trước request và ràng buộc result theo identity/token/generation. Loại manual picker trong luồng thường, không xóa backend API cũ.
- [ ] Chạy targeted Vitest, `npm run typecheck -w apps/crm-web` và lint phù hợp PASS; kiểm thử contact shell vẫn hoạt động và không dùng cache khác tenant. Commit frontend/tests.

## Task 4: Browser, vận hành và exit

**Files:** `apps/crm-web/tests/e2e/` relevant specs, `docs/operations/` runbook, `docs/engineering/03-ACCEPTANCE-MATRIX.md`, handoff đúng ngày.

- [ ] Viết/chạy browser test dùng IdP thật: owner và nhân viên có membership vào đúng contact không click chọn tenant; user không có quyền không thấy contact; revoke/suspend và logout/đổi user xóa dữ liệu phiên cũ. Kiểm tra contact list/detail và action theo role, không tạo quyền giả. Dùng test database riêng, không tác động dữ liệu thật.
- [ ] Viết runbook inventory tenant/membership/contact, operator chọn UUID, cấp cấu hình an toàn, provisioning owner qua flow được ủy quyền, kiểm tra, rollback và tác động config restart. Dry run trên database test/copy được bảo vệ; không thực hiện migration dữ liệu thật. Ghi rõ nếu multi-tenant dữ liệu tồn tại cần quyết định riêng.
- [ ] Chạy focused contract, integration, frontend và browser tests liên quan; actual-base SDK/contract checks khi có diff. Ghi SHA, lệnh, pass/fail/skip và môi trường. Full suite chạy GitHub CI tại exit chỉ khi được phép; nếu không chạy ghi NOT RUN, không tự push/start CI.
- [ ] Review isolation, revocation, error/correlation, config thay đổi, cache và rollback. Cập nhật matrix/handoff với evidence thực; security FAIL/deferred, Wave 2/P0 OPEN và acceptance drills còn thiếu. Wave 2.5 functional checkpoint không phải P0 done. Commit docs/tests liên quan.
