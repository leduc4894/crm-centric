# ADR-027 — Nghiệm thu tích hợp trực tiếp với ứng dụng độc lập

Ngày: 2026-12-03
Trạng thái: được người dùng chốt; cập nhật phạm vi sản phẩm và nghiệm thu. Không phải bằng chứng kiểm thử đã đạt.

## Quyết định

CRM tích hợp các ứng dụng ngoài qua connection trực tiếp và API/webhook có phiên bản. Ứng dụng ngoài hoạt động độc lập, có thể chạy trên host khác; không dùng chung database hoặc tham chiếu project nội bộ CRM. Không yêu cầu ứng dụng được đóng gói thành module, có manifest hay cài DemoModule để dùng hoặc nghiệm thu luồng mới.

Thay tiêu chí remote DemoModule E2E cũ bằng **E2E với ứng dụng ngoài độc lập qua direct connection**. Bài nghiệm thu phải dùng network và boundary thực, chứng minh cấu hình connection, gửi event đã ký, nhận bền vững trước ACK và kết quả downstream phù hợp luồng đã triển khai; kiểm tra duplicate, cách ly tenant, sự cố và phục hồi, cùng lifecycle connection. Ghi commit, môi trường, lệnh và bằng chứng thực tế. Không suy ra E2E thành công từ unit, contract hoặc integration test cục bộ. Các bài kiểm thử concurrent duplicate, tenant isolation, outage/recovery và restore vẫn bắt buộc ở phạm vi acceptance tương ứng; full restore là Wave 5/P0.

Quyết định này thay yêu cầu DemoModule/manifest như prerequisite trong README, PRD, AGENTS và acceptance matrix. Tài liệu/ADR/plan cũ có thể vẫn mô tả baseline module tại thời điểm lập; đọc chúng như lịch sử khi mâu thuẫn với quyết định này. Phạm vi panel và SSO giữa các ứng dụng cần quyết định riêng, không mặc nhiên bị loại hoặc trở thành prerequisite direct connection.

## Tương thích và triển khai

Không xóa hay tự động chuyển đổi các route, contract, credentials, data hoặc công việc đã nhận của integration v1. Một quyết định về phạm vi sản phẩm không đồng nghĩa được phép phá hợp đồng cũ: thay đổi breaking vẫn cần ADR áp dụng, phương án migration/rollback bảo toàn dữ liệu và consumer tests. Actual-base compatibility hiện vẫn `SCHEMA_COMPATIBILITY_REVIEW_REQUIRED`; các phát hiện installation v1 và việc phối hợp consumer được ghi ở [disposition](../engineering/22-wave-3-direct-event-compatibility.md). Quyết định này không tuyên bố compatibility hoặc security PASS và không cho phép deploy.

## Trạng thái bằng chứng

Các bài PostgreSQL/OpenBao, contract, SDK và frontend cục bộ là bằng chứng từng phần, không phải remote direct E2E. Remote direct E2E và các drill acceptance chưa hoàn tất; xem [handoff](../handoff/2026-12-03-plan-3-retirement-exit-handoff.md) và [acceptance matrix](../engineering/03-ACCEPTANCE-MATRIX.md). Production OpenBao và security gates vẫn theo quyết định hiện hành.
