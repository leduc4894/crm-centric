# Wave 3 Plan 2 — Quyết định còn thiếu cho installation

> **2026-12-03 scope update:** [ADR-027](../architecture/17-ADR-027-DIRECT-INTEGRATION-ACCEPTANCE.md) replaces the DemoModule requirement with independent direct-connection E2E. Legacy module/panel/SSO references below record the earlier baseline, not current prerequisites; compatibility and security obligations still apply.

**Trạng thái:** Người dùng đã duyệt [ADR-022](../architecture/12-ADR-022-INSTALLATION-PROTOCOL-DRAFT.md), gồm thay thế v1 breaking và hoãn cross-origin cho flow đầu. Các phương án dưới đây là lịch sử quyết định. Cutover vẫn cần consumer owners và bằng chứng migration/rollback. Implementation nội bộ hiện không mở public installation flow; approval trả `PUBLISHER_TRUST_UNAVAILABLE` cho đến khi có operator trust source có thể phối hợp với revoke. P0/DemoModule không thay đổi. [Plan 2](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md) · [contract gate](19-wave-3-contract-decision-gate.md) · [callback v1](../contracts/MODULE-CALLBACKS.md).

## 1. Tiếp nhận installation bất đồng bộ

**Xung đột:** `POST /api/v1/integrations/installations` chỉ nhận `manifestUrl`, phải persist work trước `202` và fetch bất đồng bộ, nhưng response `Installation` bắt buộc `moduleId`, `version`, `manifestHash` vốn chưa biết. Không thể tự bịa giá trị hoặc trả thành công trước khi persist.

**Đề xuất A:** 202 trả receipt mới gồm `id` và trạng thái `discovered`; client dùng `GET` để theo dõi cho đến khi manifest được kiểm tra. Contract GET/list cần thể hiện riêng trạng thái trước và sau discovery, bao gồm lỗi có reason/correlation; xác định retention và idempotency trước khi publish. Đây là **dự kiến breaking** với consumer trông chờ `Installation`; cần consumer cũ/mới, ADR, phương án versioning/migration và rollback. Ưu điểm là giữ đặc tính bất đồng bộ và không bịa metadata.

**Phương án B:** API phiên bản mới với receipt riêng, giữ v1 cho consumer cũ sau khi xác định được cách đáp ứng v1 an toàn. Không được tuyên bố v1 đã khả thi nếu xung đột chưa giải quyết. Chọn phiên bản/path và chính sách sunset là quyết định riêng. Không đề xuất fetch đồng bộ như giải pháp mặc định vì trái contract hiện hành và thay đổi failure/latency semantics.

## 2. Signed challenge

**Thiếu:** tài liệu yêu cầu challenge chứng minh endpoint giữ credential và bind source, nhưng chưa định nghĩa request/response, bytes được ký, TTL, replay, lỗi hoặc rotation; không thể cho hai hệ thống độc lập triển khai tương thích.

**Đề xuất để đặc tả:** CRM tạo nonce ngẫu nhiên một lần, gắn tenant/installation/source, key ID, thời hạn và challenge ID; gửi qua endpoint HTTPS đã pin và xác thực theo policy SSRF. Receiver trả proof HMAC trên framing có domain separation và byte encoding được định nghĩa chính xác trong schema/version mới. CRM so sánh constant-time, kiểm tra thời hạn, source, key đang hoạt động và atomic consume; retry có identity ổn định và không chấp nhận replay sau consume. Không đưa credential vào URL/log; lỗi có reason/correlation. Chưa chốt URL, framing, status hay TTL — cần bản protocol có vector độc lập, contract consumer tests, ADR/migration nếu ảnh hưởng v1, và quyết định review trước code. Challenge không thay publisher trust hay tenant authorization.

## 3. Duyệt origin khác

**Thiếu:** callback v1 bắt buộc tenant admin phê duyệt cross-origin trong snapshot; `ApproveInstallation` chưa có trường biểu đạt tập origins đó. Operator private-network allowlist là điều kiện bổ sung, không do tenant tự cấp.

**Đề xuất A:** mở rộng approval versioned để gửi danh sách canonical HTTPS origins, ràng buộc với exact manifest hash/revision, yêu cầu tập là subset origins đã khám phá và operator policy; audit và reject stale/mismatch. Thêm property với `additionalProperties: false` ở consumer cũ có thể không tương thích: chạy actual-base gate và consumer tests, không kết luận trước.

**Phương án B:** tạm từ chối mọi cross-origin cho flow đầu, giữ same-origin; bổ sung API versioned sau. Cần xác minh không làm hỏng acceptance hiện hành hay Demo trước khi chọn. Không tự coi im lặng là phê duyệt origin.

## 4. Publisher trust và approval

**Tình trạng:** verifier có thể kiểm chữ ký từ danh sách được truyền vào, nhưng chưa có authority runtime được quản lý bởi operator và chưa serialize revoke với approval. Fingerprint đã lưu không chứng minh key vẫn trusted. SQL đang chặn mọi approval mới bằng `PUBLISHER_TRUST_UNAVAILABLE`; không bỏ chặn bằng việc tự cung cấp boolean/proof từ client.

**Đề xuất:** operator quản lý trust entries có `(moduleId, keyId, public key, allowed origins, status, revision)` và audit; quyền operator tách tenant admin. Tại approval, xác minh exact snapshot/provenance với entry active, và serialize thay đổi trust/revoke với approval qua cùng cơ chế transaction/lock hoặc revision CAS được chứng minh. Revoke sau approval phải dẫn tới hành vi lifecycle fail-closed và audit theo contract; mô tả tác động với in-flight work. Các quyết định về API/quản lý trust và versioning phải được cụ thể hóa và test bởi operator, không đưa private key/token vào repo.

## Gate và bước tiếp theo

Đã chọn 1A và 3B, signed challenge và operator trust. Kiểm chứng protocol/consumer với exact wire bytes trước runtime. Nếu thay đổi breaking, phê duyệt ADR, migration/rollback và consumer tests theo AGENTS.md. Trước production, chờ image OpenBao chính thức đã vá theo quyết định người dùng, pin và scan lại; image hiện tại chỉ dùng test cô lập. Task 7, Plan 2 exit, Wave 3, remote DemoModule và P0 vẫn OPEN.
