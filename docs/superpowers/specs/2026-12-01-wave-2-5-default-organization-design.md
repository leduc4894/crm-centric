# Wave 2.5 — Tổ chức mặc định: thiết kế

**Trạng thái:** dự thảo để review; chưa phê duyệt triển khai. Người dùng yêu cầu thêm wave phụ sau Wave 2: MVP có một tổ chức trong trải nghiệm, giữ khả năng mở rộng về sau. [Roadmap](../../roadmap/01-BACKLOG.md), [handoff](../../handoff/2026-12-01-crm-redesign-handoff.md), [Wave 2 evidence](../../engineering/16-WAVE-2-EXIT-VERIFICATION.md) và các contract/acceptance hiện hành vẫn áp dụng. Wave 2 và P0 OPEN; security FAIL/deferred không phải PASS.

## Mục tiêu và ranh giới

Người đã đăng nhập và có membership active vào tổ chức mặc định được mở CRM/contact mà không cần chọn tenant. Owner vẫn mời/quản lý nhân viên và phân quyền theo cơ chế hiện có. Người không có quyền không thể dùng CRM chỉ vì biết hoặc mặc định tenant ID. Không xây onboarding nhiều tổ chức, không xóa tenant ID/RLS, không tự tạo membership khi đăng nhập, không thay đổi chức năng contact, không tuyên bố hệ thống đã sẵn sàng SaaS.

Các lựa chọn đã cân nhắc: (1) tự chọn tenant active đầu tiên — ít thay đổi nhưng có thể chọn nhầm tổ chức, đặc biệt khi membership có nhiều trang; (2) xóa mô hình tenant — tốn migration, mất lớp cách ly và làm khó mở rộng; (3) **operator xác định một tenant mặc định rõ ràng, client chỉ chọn sau khi xác minh membership** — giữ dữ liệu/contract và đáp ứng UX. Chọn phương án 3 theo hướng sản phẩm người dùng đã đồng ý; cơ chế cấu hình chi tiết được chốt trong plan sau khảo sát.

## Trạng thái hiện tại

`App.tsx` gắn `TenantProvider` và `TenantPicker`; provider gọi `GET /api/v1/tenants`, phân trang và chỉ chọn active tenant khi người dùng bấm. `ContactShell` yêu cầu `selectedTenantId`; client gửi tenant context, backend kiểm membership, quyền và tenant transaction. Các API create tenant/membership đã có; local database bootstrap không đồng nghĩa bootstrap tổ chức production. Không giả định đã có cấu hình default tenant hay dữ liệu production cụ thể.

## Định danh và khởi tạo

- Mỗi deployment MVP có đúng một **default tenant ID do operator cấu hình**, UUID tham chiếu tenant đã tồn tại. ID không phải credential; config phải được xác thực cú pháp và cung cấp qua cấu hình deployment được bảo vệ khỏi sửa trái phép. Không hardcode tenant/owner hoặc secret trong source, không suy ID từ email, tên, tenant đầu tiên hay browser storage.
- Với database đã có dữ liệu, operator kiểm kê tenants, memberships và tenant gắn với contact, rồi chỉ định rõ tenant đúng; không di chuyển, gộp hoặc xóa tenant/contact. Không đoán khi không rõ tổ chức nào đúng. Với database mới, dùng luồng tạo tenant/owner hiện có nếu đáp ứng yêu cầu, hoặc thiết kế thao tác bootstrap operator có xác thực/ủy quyền, audit và idempotency; không cho người đăng nhập đầu tiên tự trở thành owner. Không tự cấp owner hoặc tạo tenant mới khi app startup thiếu config.
- Config thiếu, sai, tenant không tồn tại/suspended hoặc bootstrap không hoàn tất: fail closed với reason token và correlation ID, hiển thị hướng dẫn liên hệ quản trị, không chọn tenant khác. Không tiết lộ tồn tại tenant cho principal không được phép. Kế hoạch chi tiết phải xác định chính xác boundary và reason tokens, phân biệt lỗi cấu hình operator với người không có quyền.
- Việc thay đổi default là thao tác operator có kiểm soát và audit; không chuyển dữ liệu hay membership ngầm. Tài liệu rollout/rollback phải nêu backup, ảnh hưởng tới phiên/cache và cách khôi phục cấu hình cũ; nếu cần migration dữ liệu hoặc có nhiều tổ chức đang dùng, lập kế hoạch riêng trước khi thay đổi.

## Đăng nhập và truy cập

Sau OIDC login, client lấy tenant ID mặc định từ cấu hình đáng tin cậy theo cơ chế sẽ được chốt contract-first, sau đó xác minh tổ chức đó có trong danh sách membership active của chính issuer/sub hiện tại, hoặc dùng endpoint server tương đương đã được thiết kế và review. Danh sách phân trang: không kết luận không có quyền chỉ vì default không nằm trong trang đầu; có thể tìm qua các trang có bound rõ ràng hoặc bổ sung endpoint lookup an toàn. Không thay backend membership check bằng quyết định UI. Nếu thêm public endpoint/response, xem xét compatibility và generated SDK; breaking diff cần ADR, migration và consumer tests.

Tenant context tiếp tục được gắn trong request theo contract; mọi API vẫn kiểm active membership, role và tenant transaction/RLS. ID cấu hình hay header không tự cấp quyền. Hủy request và xóa/cô lập tenant state, cache, draft và client khi logout, identity/token thay đổi, default thay đổi hoặc membership bị thu hồi; response cũ không được phục hồi quyền hay hiển thị dữ liệu của phiên trước. Với 401 xử lý theo auth flow; 403/tenant suspended không tự thử tenant khác. Mọi failure đóng có reason token và correlation ID an toàn.

## Giao diện

Sau khi xác thực và xác minh membership, vào trang CRM hiện có; không hiển thị danh sách/chọn tenant trong luồng mặc định. Giữ sign-in/sign-out, trạng thái loading, retry khi có lỗi mạng và thông báo dễ hiểu khi không có quyền. Không hiển thị dữ liệu contact hoặc draft của phiên cũ khi đang xác minh. Các tính năng contact, tag, field, timeline, search, ETag conflict và accessibility giữ hành vi đã có. Cách operator cấu hình default là tác vụ vận hành, không tạo UI quản lý tenant đa tổ chức trong wave này.

## Kiểm thử và rollout

- RED → GREEN → refactor; test liên quan local, full suite trên GitHub CI tại wave exit theo quyết định kiểm thử đã có, không chạy full suite local. Kiểm tra contract/SDK/consumer và actual-base compatibility nếu thay đổi public contract; không bypass gate.
- Focused frontend: login thành công tự chọn đúng default, default ở trang membership sau, không membership/suspended/thiếu cấu hình, timeout/retry, 401/403, logout/đổi user/token/default khi request cũ còn chạy, stale response và cache/draft isolation. Browser test với IdP thật cho owner và nhân viên được cấp quyền, một tài khoản không có quyền; kiểm tra contacts list/detail và thao tác phù hợp quyền.
- Integration PostgreSQL/Testcontainers: tenant header giả, principal thuộc tenant khác, membership revoked/suspended, RLS và pool isolation; bootstrap idempotency/concurrency và audit nếu có cơ chế bootstrap mới. Không dùng in-memory chứng minh isolation.
- Trước rollout kiểm kê existing tenant/contacts/membership; thực hiện dry run trên bản sao không nhạy cảm hoặc được bảo vệ, backup và runbook rollback. Không chuyển dữ liệu dựa vào giả định; chứng minh cấu hình sai không cho truy cập. Ghi candidate SHA, lệnh, pass/fail/skip và giới hạn.

## Exit và các quyết định cho plan

Wave 2.5 hoàn thành chức năng khi người dùng được phân quyền vào đúng tổ chức và contacts không cần chọn tenant; tài khoản không có quyền/suspended bị từ chối; regression và bootstrap/rollback có evidence. Full suite GitHub CI và acceptance phải ghi kết quả thật; AGENTS.md yêu cầu remote DemoModule E2E, concurrent duplicate, tenant isolation, outage/recovery và restore drills trước mọi claim done. Các drill sau wave và security deferred vẫn OPEN; không suy diễn P0 closure từ wave phụ này.

Plan chi tiết phải chọn nguồn cấu hình tenant ID, cách phân phối đến client mà không mở rộng quyền, pagination/lookup, provisioning operator dựa trên runtime thực tế, contract diff và actual-base consumer checks, test commands và candidate. Nếu phát hiện API hiện tại không thể đáp ứng mà không thay contract hoặc dữ liệu, lập ADR/migration và review theo quy định; không tự phê duyệt breaking change. Wave 3 cũ trên `wave-3-reserve` và stash được giữ nguyên để đánh giá, không tự xóa hoặc merge.
