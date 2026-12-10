# PRD — CRM MVP (P0)

## Vấn đề
Một tổ chức cần lưu trữ leads/contacts, phân quyền nhân viên, theo dõi các điểm tương tác từ ứng dụng bên ngoài và tự động hóa đơn giản; sau này mở rộng thành CRM+Marketing Automation mà không viết lại.

## Đối tượng
- Platform Owner: quản lý môi trường, policies, observability.
- Tenant Admin: thiết lập team, invites, integrations, custom fields.
- CRM Agent: tìm kiếm, tạo/sửa contacts, tags, timeline.
- Marketing Operator: định nghĩa rule trigger→condition→action (theo quyền).
- Integration Developer: kết nối ứng dụng độc lập và gửi event đã ký.

## User stories P0
| ID | Story | Acceptance ngắn |
|---|---|---|
| US-01 | Admin tạo tenant, invite member | Không lộ dữ liệu tenant khác; invite có expiry |
| US-02 | User đăng nhập qua OIDC | OIDC PKCE, logout/session policy, issuer/audience verified |
| US-03 | Agent tạo/sửa/tìm contact | unique ID, optimistic concurrency, pagination/filter, audit |
| US-04 | Gắn tags/contact custom fields | schema validation và tenant isolation |
| US-05 | Xem Contact 360 timeline | Event hiển thị theo thời gian, source attribution, dedup |
| US-06 | Admin cấu hình connection đến ứng dụng ngoài | Kiểm tra tenant, quyền, credential, catalog và endpoint an toàn; không yêu cầu manifest |
| US-07 | Ứng dụng ngoài gửi event qua connection | Xác thực chữ ký, chống replay, nhận bền vững trước ACK và dedup theo connection |
| US-08 | Workflow P0 tự động xử lý event | trigger match → condition → built-in action addTag; execution history |
| US-09 | Ứng dụng ngoài bị offline, retry | Outbox persisted, retry exponential backoff, DLQ, replay |
| US-10 | Connection bị disable hoặc ngừng vĩnh viễn | Chặn công việc mới theo lifecycle; giữ dữ liệu và công việc đã nhận |
| US-11 | Trải nghiệm liên kết hoặc panel ngoài | Phạm vi và hợp đồng UI/SSO cần xác định riêng; manifest/module panel cũ không là prerequisite của direct connection |
| US-12 | Ứng dụng ngoài độc lập kết nối CRM | E2E qua connection trực tiếp, không sửa CRM Core hoặc dùng chung DB; xem ADR-027 |

## Chức năng có điều kiện / loại khỏi P0
- Deals/pipeline đầy đủ, marketing email campaigns và gửi bulk email: P1.
- Drag-and-drop workflow builder: P2, P0 chỉ form cấu hình rule với audit/version.
- Trading journal, LMS lesson, Backcom ledger: không xây trong CRM MVP; chỉ tích hợp demo.
- Payment/billing/commerce, no-code custom module marketplace, AI scoring: roadmap.

## Pilot và giả thuyết sản phẩm
- P0 là pilot nền tảng Customer 360 + integration/automation, chưa phải CRM sales pipeline đầy đủ. Giả thuyết ban đầu: team vận hành cần xem activity ngoài CRM và tự gắn tag/action mà không copy dữ liệu thủ công; đây là giả thuyết cần xác nhận với khách hàng, không phải market evidence.
- Pilot dùng synthetic data trước. Luồng cần quan sát: admin cài integration/link record, agent tìm contact/xem nguồn activity, operator cấu hình rule bằng form và xem outcome/error/retry. Ghi task completion, thời gian hoàn thành, thao tác thủ công còn lại và lý do thất bại.
- Trước real-data/commercial pilot, product owner xác nhận nhóm người mua đầu tiên, luồng tiết kiệm công việc và tiêu chí pilot với họ; privacy/retention policy phải được chốt. Không coi remote demo kỹ thuật là bằng chứng product-market fit; không mở deals/marketing/AI để thay thế việc xác nhận nhu cầu.

## Non-functional requirements P0 (mốc mục tiêu cần benchmark, không phải cam kết thực tế)
- Contact list p95 < 400ms tại 50k contacts/tenant, 50 concurrent users trong môi trường benchmark xác định.
- Durability invariant: không mất accepted event trong process/worker crash và network outage khi committed PostgreSQL storage còn nguyên; chấp nhận at-least-once, dedup đúng. ACK chỉ sau commit.
- Processing SLO: 99% accepted events được xử lý trong 60s khi dependencies healthy; báo cáo riêng unmatched/blocked/DLQ và tổng backlog, không che event chưa xử lý. Disaster recovery theo RPO/RTO riêng bên dưới.
- Tenant A không thể đọc/sửa/truy xuất event của Tenant B, cả API, search, worker và export.
- Audit mọi contact mutation, role/permission change, connection lifecycle và automation action.
- Recovery: RPO <= 15 phút, RTO <= 4 giờ là mục tiêu thiết kế; đo bằng restore drill.
- API breaking changes có gate trong CI; rolling upgrades bảo toàn backward compatibility.

## Definition of Done của MVP
[Xem checklist chi tiết: `engineering/01-TDD-ACCEPTANCE.md`]. P0 hoàn thành khi E2E ứng dụng ngoài qua connection trực tiếp, tenant isolation, concurrent duplicate, outage/recovery, restore và các kiểm thử acceptance còn áp dụng đều đạt; phạm vi SSO/panel được quyết định riêng. Không xem demo UI là bằng chứng hoàn thành hệ thống.
