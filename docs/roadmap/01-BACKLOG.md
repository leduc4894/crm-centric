# Phased Delivery Plan / Sprint Backlog

## Định hướng sản phẩm — 2026-12-01

CRM là trung tâm nhận diện khách hàng, timeline và điều phối automation; Trading, LMS và các ứng dụng vệ tinh sở hữu nghiệp vụ/dữ liệu của chúng, chạy độc lập và giao tiếp qua API/sự kiện. Người quản trị tự cấu hình trigger, điều kiện và hành động trên CRM. MVP phục vụ một tổ chức: dùng tenant mặc định, giữ tenant isolation và RBAC hiện có; chưa xây trải nghiệm onboarding đa tổ chức. Đây là hướng roadmap mới, không khẳng định các tính năng đã triển khai hoặc hệ thống đã sẵn sàng SaaS.

Theo [ADR-027](../architecture/17-ADR-027-DIRECT-INTEGRATION-ACCEPTANCE.md), P0 dùng direct connection và E2E với ứng dụng ngoài độc lập; DemoModule/manifest không là prerequisite. Contract cũ vẫn cần compatibility và migration review trước thay đổi breaking. Không dùng roadmap làm bằng chứng acceptance hoặc miễn security; lịch sử và công việc cũ được giữ để đánh giá.

## Wave 0 — Repo / architecture runway

**Scope cập nhật 2026-11-12:** [CI MVP và hardening trước production](../engineering/09-WAVE-0-CI-MVP-SCOPE.md). Wave 0 vẫn OPEN; workflow hiện tại chưa điều chỉnh theo quyết định này.
- ADR and module boundary baselines, repo scaffolding, compose local stack.
- Install .NET 10/EF Core 10 and front-end toolchain versions; CI build/unit tests.
- Fake OIDC provider for tests, production-ready IdP config documented.
**Đã kiểm chứng local:** .NET scaffold/locked build, PostgreSQL migration/least privilege,
SDK-free Compose clean-source startup, structured JSON logs + Activity trace IDs,
fake OIDC test issuer và Keycloak riêng. Xem [Plan 2 evidence](../engineering/06-WAVE-0-PLAN-2-VERIFICATION.md).
Production IdP configuration đã document, chưa deployed/auth-verified. Local Plan 2
final review Approved (0 Critical/Important); [review và optional follow-ups](../superpowers/reviews/2026-11-10-wave-0-plan-2-final-review.md).
**Đã kiểm chứng local (Plan 3):** frontend toolchain/build (React/Vite workspace, typecheck/lint/test/build),
generated TS/C# SDK compile + đóng gói + consumer độc lập, và breaking/security/schema gate tại base Git
với aggregate fail-closed. Xem [Plan 3 evidence](../engineering/07-WAVE-0-PLAN-3-VERIFICATION.md).
**Exit còn OPEN:** application/security/container CI, remote CI run và toàn bộ Wave 0/P0 runtime.
Local Plan 4 replaces the old contract-only workflow with `.github/workflows/wave0.yml`.
[Plan 4 evidence](../engineering/08-WAVE-0-PLAN-4-VERIFICATION.md) records failed original backend/Compose jobs, real security/image findings, coverage gaps and unprovisioned independent trust. Final-SHA full gates and remote PR/main/cancellation evidence are missing; no Wave 0/P0 closure or governance enforcement claim.

## Wave 1 — Identity + Tenancy
- OIDC login, organizations/tenants, membership, RBAC, RLS and audit.
- Cross tenant negative tests and token security suite.
**Exit:** independent tenant A/B sessions prove no leak.

## Wave 2 — CRM Contacts
- Contacts CRUD, filters/pagination, tags, custom field definitions and values, activity timeline.
- Optimistic concurrency, audit, contacts API contract, TS client generation.
- Sau Plan 4: Plan 5 TanStack Query → Plan 6 Table → Plan 7 Router → Plan 8 Form; mỗi plan review và test liên quan local. TanStack Virtual để sau khi có nhu cầu đo được. Plan 9 là Wave 2 exit và full suite trên GitHub CI. Xem [Wave 2 design](../superpowers/specs/2026-11-27-wave-2-crm-contacts-design.md).
**Exit:** 50k contacts/tenant, 50 concurrent users; p95 <400ms trong benchmark environment ghi rõ CPU/RAM/DB/network; permission/concurrency/audit tests pass. Chỉ seed fixture không đủ đóng wave.
**Checkpoint 2026-11-28:** [Wave 2 evidence](../engineering/16-WAVE-2-EXIT-VERIFICATION.md) identifies hosted candidate `1e78b78`: five non-security jobs passed, default-list p95 112.82 ms with 50k contacts and 50 users. Security and aggregate failed; user deferred security. Search p95 1643.72 ms remains diagnostic follow-up. Exit/P0 are not declared closed: see the evidence limitations and AGENTS.md acceptance prerequisites.

## Wave 2.5 — Tổ chức mặc định

- Một tổ chức mặc định cho trải nghiệm MVP; đăng nhập và chọn tổ chức tự động sau khi xác minh membership active. Giữ tenant ID, RBAC, RLS, audit và các API Wave 1–2.
- Operator xác định tenant hiện có hoặc khởi tạo an toàn bằng luồng được cấp quyền; không tự chọn tenant đầu tiên, không tự cấp membership hay chuyển dữ liệu. Giao diện báo rõ khi thiếu quyền hoặc tổ chức không khả dụng.
- Kiểm thử đăng nhập, membership, tài khoản đổi/đăng xuất, contact và dữ liệu hiện có; không thay đổi contract nếu không cần. Thiết kế: [Wave 2.5](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md).
**Exit dự kiến:** người dùng được cấp quyền vào contact không phải chọn tenant; người không có quyền bị từ chối; bằng chứng tenant isolation, contact regression và bootstrap/migration có thể kiểm tra. Đây không thay các acceptance P0 còn OPEN.

## Wave 3 — Kết nối và sự kiện

- Quản trị kết nối tới các ứng dụng độc lập; thiết kế credential, scope, thu hồi và kiểm tra endpoint an toàn cho tenant mặc định. Không yêu cầu hệ thống vệ tinh triển khai như module hoặc dùng chung database/project nội bộ CRM.
- Liên kết contact với ID bên ngoài theo nguồn kết nối; xử lý sự kiện chưa khớp qua hàng đợi review. Không tự gộp theo email.
- Nhận nhiều loại event từ nhiều ứng dụng với contract versioned, xác thực nguồn, chống replay/trùng và lưu bền vững trước ACK; worker đưa event vào timeline có provenance. Các ví dụ Trading/LMS không giới hạn danh sách event. Source tự tính nghiệp vụ: Trading tính lot rồi phát event; CRM không phải nguồn tính lot.
- Thiết kế kết nối outbound và cơ chế delivery bền vững cho action API: retry có giới hạn, idempotency, trạng thái lỗi và xử lý lại an toàn. Contact mutations vẫn tuân tenant, quyền và ETag theo [quy tắc conflict](../architecture/05-EVENTS-SYNC-AUTOMATION.md).
- Quản trị catalog các loại event và action theo kết nối để admin chọn khi tạo rule; thêm rule dùng capability đã cấu hình không cần code. Kết nối ứng dụng hoặc action mới cần khai báo contract/cấu hình và có thể cần adapter, không giả định mọi API đều no-code. Xác thực inbound event và outbound action tách biệt, credential giới hạn scope và lưu an toàn phía server; HMAC/OAuth/API key chọn trong thiết kế chi tiết.
- Xây ứng dụng mô phỏng Trading và LMS độc lập để kiểm tra boundary; chi tiết giao thức, lưu credential và trải nghiệm cấu hình cần được thiết kế contract-first. Manifest registry, publisher trust và tự động cài module không mặc định là yêu cầu của luồng mới.
Plan 4 đã triển khai review thủ công, gắn event vào timeline và projection worker trong host; các kiểm thử tập trung local và review độc lập đã chạy. Worker cần operator cấp quyền riêng và bật cấu hình; compatibility gate chế độ reviewed đã qua với verdict breaking có review, các gate triển khai vẫn mở. [Handoff Plan 4](../handoff/2026-12-03-wave-3-plan-4-implementation-handoff.md)

Plan 5 candidate đã có operator UI và focused local exit tests **209/209 pass** trên source `a637bbc8`; contract reviewed-breaking gate pass trên `5d8dfb0a`. **Chưa đạt rollout/P0**: worker và authority production chưa được provision; receiver v3 permanent-dedup cần chứng minh dedup vĩnh viễn và bảo toàn qua restore. Receiver v1/v2 với retention hữu hạn tiếp tục fail closed khi kết quả không rõ; đây là giới hạn so với phạm vi retry ban đầu. Xem [readiness vận hành](../operations/15-DIRECT-ACTION-DELIVERY.md), [evidence tập trung](../engineering/24-WAVE-3-PLAN-5-EVIDENCE.md) và [handoff](../handoff/2026-12-04-wave-3-plan-5-handoff.md).

Plan 6 đã triển khai ví dụ Trading và LMS chạy độc lập cùng kiểm thử tích hợp local trên source `63ff6983`; xem [evidence và giới hạn](../engineering/26-WAVE-3-PLAN-6-EVIDENCE.md). Đây chưa phải review độc lập, rollout hoặc P0; contract review pin cũ không bao phủ source mới. Full suite và hosted CI tiếp tục thuộc Plan 7.

Plan 7 đang triển khai: sender example có claim bền vững và test phục hồi, projection worker yêu cầu DB TLS xác minh và giới hạn quyền, CI yêu cầu suite examples. VPS độc lập đã chạy smoke receiver và stale-store fence qua HTTPS; chưa chứng minh luồng CRM-to-app từ xa hay restore phối hợp. Security findings, MCP CVE, reviewed contract gate trên candidate cuối, hosted CI và acceptance vẫn mở. Xem [evidence Plan 7](../engineering/27-WAVE-3-PLAN-7-EVIDENCE.md).

**Exit dự kiến:** event từ Trading mô phỏng chạy khác process/host được nhận và gắn đúng contact trên timeline; duplicate/replay, sai credential/tenant, unmatched, outage/recovery và delivery tới receiver độc lập được kiểm thử có evidence. Điều kiện exit chính thức cần đối chiếu acceptance hiện hành trước khi thực hiện; không tuyên bố P0 đạt.

## Wave 4 — Automation do CRM điều phối

- Giao diện CRM cho admin tạo, xem, sửa, bật/tắt rule theo dạng event → điều kiện → một hoặc nhiều hành động được hỗ trợ; không yêu cầu visual builder kéo thả hay chạy code tùy ý trong MVP.
- Rule versioned, condition DSL giới hạn, lịch sử thực thi, quyền truy cập, retry/replay an toàn và xử lý conflict contact; thiết kế chi tiết phải đánh giá rule kết hợp nhiều event/trạng thái theo thời gian và xác định phạm vi MVP, chưa giả định đã hỗ trợ; hành động gồm gắn tag CRM và gọi API ứng dụng đích theo contract được cấu hình.
- Ví dụ: Trading tự phát event đã đạt ngưỡng, kèm giá trị lot; CRM kiểm tra `lot ≥ 100`, rồi yêu cầu LMS cấp khóa học/tài liệu. LMS sở hữu và thực hiện việc cấp quyền. Quy định đơn vị, kỳ tính, điều kiện trùng lặp và quyền thu hồi sẽ được chốt trong spec/contract.
**Exit dự kiến:** admin tạo rule qua UI và chứng minh luồng Trading mô phỏng → CRM → LMS độc lập, đúng contact, đúng điều kiện và một logical action dù event được gửi lại; test race, lỗi, retry và tenant isolation. Không suy diễn exactly-once trên mạng.

## Wave 5 — Hardening / MVP release

- End-to-end UX, Playwright, failure injection, security testing, backup/restore, dashboards, docs, operator runbook and release checklist.
- Apache ECharts là lựa chọn chart đã duyệt nếu P0 dashboard cần biểu đồ; đánh giá và kiểm thử khi thực sự triển khai. Xem [technology radar](02-TECH-RADAR.md).
- Kiểm tra release cho hướng tích hợp mới, bao gồm remote E2E, concurrent duplicate, tenant isolation, outage/recovery và restore drills theo AGENTS.md; giữ nguyên trạng thái security FAIL/deferred cho tới khi được xử lý theo quy trình. Đối chiếu và cập nhật acceptance matrix/PRD/contracts trước khi áp dụng tiêu chí exit mới.
**Exit:** các điều kiện P0 và acceptance áp dụng có evidence; backup/WAL restore đo đạt RPO/RTO, không còn security blocker. Không suy diễn đã đạt từ mock hoặc focused tests.

## P1 — Product and Marketing
- Consent management, provider abstraction (SES/Postmark/etc.), transactional vs marketing mail, unsubscribe, suppressions, bounces/complaints.
- Contact-centric Temporal long-running sequences (delay/branch/cancel), segmentation, deals/pipelines, company model, basic campaigns.
- Broker when fan-out demands it; SDK NuGet/npm published, backwards-compatible webhooks.

## P2 — Rich Ecosystem
- Visual workflow builder using React Flow, contact panel widgets, reporting, integration developer portal, enhanced reconciliation, billing/license per tenant, advanced workflow versions. Manifest/registry, publisher trust, tự động provisioning và cài đặt module được xem xét nếu hệ sinh thái cần; không mặc định là prerequisite của MVP.

## P3 — Scale / Platform commercial
- Marketplace/signing/trust tiers, AI tools with human approval and auditing, ClickHouse/warehouse where event scale demands, deployment isolation, HA/multi-region, on-prem integration agent.

## P4 — Integration of real products

Ví dụ Trading/LMS mô phỏng ở Wave 3–4 chứng minh contract; kết nối sản phẩm thực tùy độ sẵn sàng API và phạm vi được duyệt.
- LMS: enrollment/progress summary, entitlement actions, not LMS DB sharing.
- Trading: consent-scoped activity snapshots and account linkage, not copying trading journal wholesale.
- Backcom: rebate settlement state and notifications only; ledger in Backcom domain.
- Third-party connectors for CRM contact export/import.

## Non-goals of MVP
Do not build a generalized plugin code loader, Kubernetes operator, fully dynamic UI marketplace, proprietary auth server, full email delivery infrastructure or distributed transaction framework.
