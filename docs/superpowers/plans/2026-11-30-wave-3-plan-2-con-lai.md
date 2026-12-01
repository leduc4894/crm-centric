# Plan 2 — Kế hoạch hoàn thành phần còn lại

> Khi được yêu cầu triển khai, dùng `superpowers:executing-plans`, một coding agent, theo đúng thứ tự và test cục bộ được chỉ định. Tài liệu này là kế hoạch bổ sung cho [Plan 2 gốc](2026-11-28-wave-3-plan-2-installation-credentials.md), không thay thế contract hoặc giảm điều kiện an toàn.

**Mục tiêu:** Hoàn thành luồng cài đặt và quản lý một module độc lập: admin yêu cầu cài → duyệt → hệ thống chuẩn bị credential → module chứng minh sở hữu → hệ thống kiểm tra và kích hoạt khi đủ điều kiện → gọi module có kiểm tra quyền → đổi khóa, vô hiệu hóa và gỡ cài đặt an toàn.

**Thiết kế:** CRM giữ intent, phê duyệt và trạng thái theo tenant; Vault giữ bí mật; Keycloak phát token có phạm vi; DemoModule chạy độc lập và hỏi authorization gate trước effect. Một authority nội bộ kiểm tra intent hiện hành trước khi cấp quyền Keycloak theo từng client. Authority chỉ là phương án đã chọn, chưa có triển khai hoàn chỉnh; phải chứng minh khôi phục sau lỗi trước khi dùng thật.

**Công nghệ:** .NET 10, PostgreSQL, Vault KV v2, Keycloak 26.8.2, xUnit/Testcontainers, Docker Compose và TLS/mTLS. Không thêm thư viện hoặc thay đổi contract nếu chưa có lý do được ghi cùng migration tương ứng.

**Thiết kế/contract:** [Wave 3](../specs/2026-11-28-wave-3-integration-kernel-design.md), [module callbacks](../../contracts/MODULE-CALLBACKS.md), [hướng dẫn lifecycle](../../operations/14-INSTALLATION-LIFECYCLE.md), [handoff hiện tại](../../handoff/2026-11-30-wave-3-plan-2-handoff.md).

## Ranh giới và trạng thái đã xác minh

- Nhánh `wave-3`, mốc đã commit `e2a19a8`. API cài đặt, store, các thành phần challenge/gate, issuer/disable worker và DemoModule đã có ở mức khác nhau; không suy ra luồng cài đặt hoàn chỉnh từ việc có file hoặc test fixture.
- CRM demo và đăng nhập hoạt động theo xác nhận của người dùng; Vault, PostgreSQL TLS và image module đã chuẩn bị. Chưa có installation DemoModule hoạt động thực tế; issuer worker chưa chạy và gate đóng.
- Keycloak đã được kiểm chứng có thể cấp `view`/`manage` cho đúng một client. Hàm cấp quyền hiện có **chưa** là authority: thiếu xác thực caller, ràng buộc intent/lease, lưu trạng thái bền vững, đối soát và thu hồi. API đăng ký `default` của Keycloak đang deprecated và registration token không quản lý được client đang disabled: không mặc định chọn nó làm giải pháp production.
- File `tests/Integration/KeycloakIssuerPermissionsTests.cs` đang có phần thử nghiệm chưa commit; lượt test đang chạy lúc dừng đã FAIL `KeyNotFoundException` tại phần đọc lại permission (`/tmp/crm-issuer-grant-readback-red.log`). Chưa xác định nguyên nhân. Không ghi đè thay đổi khác của người dùng.
- Người dùng yêu cầu bổ sung WAL và restore vào kế hoạch này để làm cùng phần còn lại. Gate vận hành và activation thật vẫn đóng đến khi có bằng chứng recovery; không gọi Plan 2/P0/remote E2E hoàn tất nếu tiêu chí tương ứng chưa đạt.
- Chỉ chạy test cục bộ liên quan từng task; không chạy GitHub Actions, push, hoặc full suite. Không yêu cầu review thủ công; tự review và ghi bằng chứng. Không ghi secret/token vào repo, log hoặc handoff.

## Điều kiện review xuyên suốt

Mỗi task phải kiểm tra sai tenant, approval/trust bị thu hồi giữa các bước, timeout/mất phản hồi, chạy lặp/đồng thời và dữ liệu nhạy cảm không xuất hiện trong log. Các thao tác mạng không được giữ transaction PostgreSQL. Mỗi task có test phù hợp, kết quả thực tế trong handoff và commit nhỏ; không báo đạt dựa trên fixture khi cần bằng chứng triển khai thật.

## Thứ tự thực hiện

### 0. Ổn định baseline và chốt giao diện authority

**Files:** `tests/Integration/KeycloakIssuerPermissionsTests.cs`, `src/Platform.Infrastructure/Integration/KeycloakClientProvision.cs`, handoff.

- [ ] Kiểm tra phần test đang sửa dở, xác định response thật của Keycloak bằng cách chỉ xem metadata không nhạy cảm; sửa hoặc loại bỏ **phần thử nghiệm do agent tạo**, không đụng thay đổi khác. Chạy `PATH="$PWD/.local/ci-dotnet:$PATH" dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'FullyQualifiedName~KeycloakIssuerPermissionsTests'`; phải PASS trước khi dựa vào test này.
- [ ] Viết rõ giao diện authority: đầu vào là tenant, installation, work/lease, issuer operation và correlation; authority tự đọc approval/intent hiện hành từ DB, không nhận client UUID, policy, audience hoặc scope tùy ý làm nguồn tin cậy. Đầu ra là `granted`, `denied` hoặc `reconciliation_required` với reason/correlation.
- [ ] Xác định identity, role PostgreSQL và endpoint nội bộ của authority; chỉ authority giữ credential có quyền tạo policy Keycloak; issuer worker không giữ credential đó. Ghi cách xác thực caller và ràng buộc chính xác từng UUID trong runbook. Không triển khai nếu không chứng minh được cả ràng buộc lẫn thu hồi quyền đã cấp.

**Xong khi:** baseline test xanh và giao diện có thể kiểm thử độc lập; không thay đổi cấu hình VPS trong task này.

### 1. Authority cấp quyền theo từng client và phục hồi sau lỗi

**Files:** `src/Platform.Infrastructure/Integration/InstallationIssuerIntentStore.cs`, `KeycloakClientProvision.cs`, authority/worker mới trong `src/Platform.InstallationWorker/` hoặc project riêng nếu cần; migration và role provisioning dưới `src/Platform.Infrastructure/Persistence/`; test trong `tests/Integration/`.

- [ ] Trước tiên viết test PostgreSQL thật và Keycloak thật: intent hợp lệ cấp đúng client; sai tenant/installation/actor/lease, approval hoặc trust bị thu hồi và yêu cầu nhắm client quản trị đều bị từ chối; không đọc secret client khác; worker không tự cấp quyền.
- [ ] Ghi intent cấp quyền bền vững trước network; tạo policy và permission định danh ổn định; đọc lại và so khớp chính xác account, client, scopes, policy, trạng thái Keycloak. Revalidate tenant/approval/lease sau network trước khi công bố kết quả.
- [ ] Thử timeout trước/sau từng POST và commit; chạy lại/đồng thời không cấp rộng hơn hoặc tạo quyền mồ côi có thể sử dụng. Nếu không chứng minh quyền chính xác hoặc cần thu hồi, giữ pending và có đường đối soát/thu hồi có audit. Không bật client hoặc đổi trạng thái installation trong task này.
- [ ] Chạy test mới cùng `KeycloakIssuerPermissionsTests` và các case issuer liên quan trong `InstallationWorkerLeaseTests`; xác nhận từng test được chọn thực sự chạy.

**Xong khi:** một authority chạy được trong fixture thực, không cần quyền realm rộng trong worker, và test chứng minh cả quyền đúng lẫn thu hồi/đối soát. Cấp quyền trong test bằng full admin chỉ để bootstrap fixture không phải bằng chứng authority production.

### 2. Chạy issuer và disable worker với cấu hình thực

**Files:** `src/Platform.InstallationWorker/Program.cs`, `InstallationIssuerProfile.cs`, `InstallationDisableProfile.cs`, `infra/stage/`, `docs/operations/14-INSTALLATION-LIFECYCLE.md`, `tests/Local/` và các test profile/worker.

- [ ] Cấp identity Keycloak và Vault có scope phù hợp, token ngắn hạn và cơ chế refresh/renew; kiểm tra hết hạn, refresh lỗi, quyền thay đổi và file profile thay đổi đều fail closed. Không dùng root token Vault hay lộ Keycloak admin endpoint công khai.
- [ ] Thiết lập đường quản trị nội bộ HTTPS, kiểm tra hostname, CA và dữ liệu thu hồi chứng chỉ; kiểm tra PostgreSQL VerifyFull với role hạn chế. Có health, startup/restart và log reason/correlation không lộ token.
- [ ] Trên môi trường demo, chỉ sau khi task 1 đạt, deploy authority/issuer/disable worker với secret riêng và test: chuẩn bị client disabled, lặp an toàn, Keycloak/Vault mất kết nối thì pending; kiểm tra CRM đăng nhập vẫn hoạt động.

**Xong khi:** các process chạy với profile thật và test âm tính đạt; chưa gọi đó là activation hoặc acceptance.

### 3. Chuyển credential và triển khai receiver độc lập

**Files:** `InstallationCredentialExport.cs`, `InstallationCredentialDelivery.cs`, `examples/demo-module/`, `infra/stage/`, `tests/Integration/IndependentReceiverGateTests.cs`.

- [ ] Thiết kế và thực hiện kênh chuyển key đã xác thực đúng recipient và generation; lưu evidence chỉ chứa reference/version, không chứa key. Kiểm tra timeout, chuyển lặp, recipient sai và approval bị thu hồi; không cấp lại key mù khi không biết kết quả.
- [ ] Deploy DemoModule và database độc lập, TLS/mTLS, issuer/gate profile và binding theo tenant; không chia sẻ DB hoặc tham chiếu project nội bộ CRM. Cấu hình gate runtime vẫn fail closed đối với recovery chưa chứng minh.
- [ ] Kiểm thử module thật: action hợp lệ, sai tenant/audience/scope, token hết hạn hoặc thu hồi, gate lỗi, request bị sửa, concurrent duplicate; chỉ request hợp lệ tạo một effect bền vững.

**Xong khi:** có bằng chứng receiver/issuer cấu hình thật cho từng trường hợp; test với recovery giả lập chỉ được đánh dấu là test cục bộ, không phải remote acceptance.

### 4. Guarded activation và re-enable

**Files:** `InstallationActivationPreflight.cs`, `InstallationActivationPreparation.cs`, issuer binding/store, API lifecycle và migration nếu cần; `tests/Integration/InstallationWorkerLeaseTests.cs`, `InstallationEndpointTests.cs`.

- [ ] Viết test cho challenge, health, giao credential, binding issuer và receiver; kiểm tra lại approval, current trust, tenant, lease và recovery barrier trước commit. Cùng transaction phải consume challenge một lần, ghi active/binding và audit; không network trong transaction.
- [ ] Khi thiếu bằng chứng hoặc bị revoke trong lúc xử lý, trạng thái vẫn chưa active. Client issuer chỉ được enable theo chuỗi có thể đối soát/thu hồi sau crash; không tạo credential usable mồ côi.
- [ ] Re-enable tạo generation/credential/challenge mới; không tự replay tác vụ đã skipped. Chạy focused tests cho thành công, replay, stale approval, crash/commit unknown và đồng thời.

**Xong khi:** implementation và local tests hoàn chỉnh; activation trên demo thật vẫn bị chặn bởi recovery ở task 6 nếu bằng chứng chưa có.

### 5. Rotation, disable và uninstall

**Files:** credential/binding store và migration, issuer/disable workers, `InstallationEndpoints.cs`, `docs/operations/14-INSTALLATION-LIFECYCLE.md`, test lifecycle/worker.

- [ ] Hoàn thiện rotation với generation mới; old/new overlap tối đa 24 giờ, hết hạn hoặc compromise phải từ chối old. Kiểm tra revoke giữa các bước và lỗi provider không tạo quyền mới ngoài ý muốn.
- [ ] Hoàn thiện disable/uninstall: local deny fence trước khi thu hồi bên ngoài; Keycloak/Vault lỗi thì pending và có reconciliation, không trả thành công sớm; giữ audit/history, tombstone ID không tái sử dụng.
- [ ] Test race send/disable, đổi khóa đồng thời, provider outage, crash trước/sau revoke, retry và re-enable fresh credential; chạy bộ test cục bộ đúng các case này.

**Xong khi:** từng lifecycle operation có kết quả và audit đúng với provider thật trong fixture; không tuyên bố hủy request từ xa đã in-flight.

### 6. WAL, lưu trữ độc lập và restore drill trên VPS

**Files:** cấu hình PostgreSQL và vận hành trong `infra/stage/`; `src/Platform.Infrastructure/Integration/IntegrationRecoveryController.cs`; `docs/operations/13-RECEIVER-TRUST.md`; runbook backup/restore mới trong `docs/operations/`; các test recovery cục bộ liên quan.

- [ ] Khảo sát phiên bản PostgreSQL, dung lượng, cách backup và những thay đổi bảo mật cần bảo toàn; chọn phương án sao lưu nền + WAL liên tục có kiểm tra tính toàn vẹn, mã hóa và cảnh báo archive lỗi. Ghi rõ mục tiêu mất dữ liệu/chậm khôi phục được đo thực tế, không tự tuyên bố con số chưa kiểm chứng.
- [ ] Chuẩn bị nơi lưu **ngoài VPS**, tách quyền và vòng đời khỏi database/Vault trên VPS. Chọn đích lưu phù hợp và cấu hình giới hạn quyền; nếu cần tài khoản hoặc thông tin truy cập chưa có, báo cụ thể cho người dùng chuẩn bị. Không xem thư mục, volume hay backup trên cùng VPS là bằng chứng độc lập.
- [ ] Thiết lập mốc độc lập và lịch sử bảo mật bao phủ mọi thay đổi đã xác nhận, bao gồm tenant, approval, membership, trust và revoke; bảo vệ riêng replay reservation và recovery barrier. WAL/backup chỉ là dữ liệu đầu vào, phải chứng minh được đối soát tới mốc độc lập, không tự coi có WAL là đã an toàn.
- [ ] Trước khôi phục, khóa recovery barrier và giữ gate đóng; sao lưu hiện trạng. Khôi phục backup và WAL vào PostgreSQL thử riêng, không ghi đè database CRM đang chạy. Phát lại/đối soát đến mốc độc lập; kiểm tra thay đổi thu hồi sau backup, tenant A/B, mất WAL, mất đích lưu và kết quả không chắc chắn. Bất kỳ thiếu bằng chứng hoặc sai lệch nào đều giữ gate đóng.
- [ ] Kiểm tra khôi phục Vault, replay reservation và external credential theo quy trình phối hợp; không restore Vault cũ rồi mở gate. Chỉ tạo epoch mới và mở lại sau khi xác minh đầy đủ. Đo thời điểm backup/WAL cuối, thời gian khôi phục và kết quả từng trường hợp; ghi runbook, bằng chứng và cảnh báo.
- [ ] Chạy test recovery cục bộ liên quan và drill thật trên VPS/đích lưu độc lập; không chạy GitHub CI hoặc full suite. Không coi backup cùng host, `pg_restore -l` hoặc test fixture là restore drill đạt.

**Xong khi:** khôi phục thật vào môi trường riêng, đối soát tới mốc độc lập và các trường hợp revoke/tenant/outage đạt; bằng chứng cho thấy gate vẫn đóng khi thiếu WAL hoặc có sai lệch. Nếu chưa có nơi lưu độc lập thì chỉ hoàn thành phần chuẩn bị, không đánh dấu task đạt.

### 7. Kiểm tra tổng hợp Plan 2 và cập nhật trạng thái

**Files:** `docs/engineering/03-ACCEPTANCE-MATRIX.md`, `docs/operations/`, handoff, plan gốc.

- [ ] Chạy focused contract tests nếu contract đổi; các test integration liên quan authority, profile, activation, receiver và lifecycle; test stage cục bộ liên quan file thay đổi. Ghi rõ tên lệnh, số pass/fail/skip, commit và điều kiện môi trường. Không chạy full suite/GitHub CI.
- [ ] Review một lượt tenant isolation, authority, trust tại thời điểm sử dụng, egress, token/secret lifecycle, race/crash, migration/rollback và log. Sửa lỗi quan trọng rồi chạy lại test đúng phần bị sửa.
- [ ] Cập nhật trạng thái task: chỉ đánh dấu phần implementation hoàn tất khi đủ test; liệt kê riêng bằng chứng remote và recovery còn thiếu. Ghi handoff, runbook, migration/rollback và reason token.

**Xong khi:** mọi task 0–6 có bằng chứng tương ứng, không còn việc code Plan 2 đang mở; nếu gate thật vẫn đóng do recovery, ghi rõ **implementation hoàn tất có điều kiện, operational acceptance chưa đạt**.

## Kiểm thử cuối và Wave 3 exit

- [ ] Sau task 6 và khi receiver/issuer đã đáp ứng điều kiện, mở gate theo quy trình đã kiểm chứng rồi chạy remote DemoModule E2E, duplicate đồng thời, tenant isolation và outage/recovery. Chỉ đánh dấu acceptance khi có bằng chứng thật; các yêu cầu Wave 3 khác vẫn thuộc exit theo thiết kế.
- [ ] Không chạy GitHub CI/full suite theo chỉ đạo hiện tại. Việc sao lưu và restore drill thực hiện trên VPS cùng nơi lưu độc lập, không phụ thuộc GitHub CI.

## Điểm chặn cần báo thay vì tự hạ yêu cầu

Thiếu quyền/cấu hình ngoài tầm truy cập; không chứng minh được an toàn của authority hoặc đối soát sau crash; cần thay đổi contract breaking chưa có ADR/migration; hoặc thiếu hạ tầng độc lập bắt buộc tại Wave 3 exit. Các phần khác tiếp tục theo thứ tự, không dừng chỉ để hỏi lại quyết định đã được giao.
