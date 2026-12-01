# Wave 3 Plan 2 — Task 1: Issuer authority và thu hồi an toàn

> Khi triển khai dùng `superpowers:executing-plans`, một coding agent, theo thứ tự bên dưới. Đây là kế hoạch bổ sung cho [Task 1 của Plan 2 còn lại](2026-11-30-wave-3-plan-2-con-lai.md), không phải phê duyệt deploy hoặc bằng chứng rằng các cơ chế đề xuất đã khả thi.

**Goal:** Một authority độc lập tiếp nhận yêu cầu chuẩn bị issuer client từ worker đã xác thực, tự xác minh tenant/approval/lease, chỉ tạo các client disabled đúng intent và xử lý kết quả không chắc chắn; thu hồi chỉ được xác nhận khi chứng minh được mọi thao tác cũ và credential liên quan đã được xử lý.

**Architecture:** Chọn hướng **authority trực tiếp thao tác provider**, không cấp quyền quản trị Keycloak cho issuer worker. Mọi mutation đi qua một ranh giới custody/admission riêng; một sổ trạng thái độc lập giữ lịch sử admission và cancellation. Đây là thiết kế đích cần được kiểm chứng, không giả định một proxy hoặc PostgreSQL lock có thể hủy HTTP request đã rời process. Nếu không chứng minh được ranh giới đó thực sự ngăn hoặc bao quát mutation trễ và bảo toàn lịch sử khi restore, chỉ cho phép trạng thái `reconciliation_required`; không xác nhận thu hồi hoặc bật runtime.

**Tech stack:** .NET 10, PostgreSQL thực qua Testcontainers, Vault KV v2, Keycloak 26.8.2, xUnit, TLS/mTLS. Không thêm dependency chưa có lý do, pin phiên bản khi thêm. Không đổi public contract nếu chưa có ADR, migration và consumer tests.

**Spec:** [Wave 3 design](../specs/2026-11-28-wave-3-integration-kernel-design.md); [Plan 2 gốc](2026-11-28-wave-3-plan-2-installation-credentials.md); [authority runbook](../../operations/15-ISSUER-PERMISSION-AUTHORITY.md); [lifecycle](../../operations/14-INSTALLATION-LIFECYCLE.md); [handoff hiện tại](../../handoff/2026-12-01-wave-3-plan-2-handoff.md).

## Phạm vi, lựa chọn và giới hạn

- Plan cũ yêu cầu grant policy theo từng client; nhánh hiện tại đã chọn **authority trực tiếp chuẩn bị disabled client trong module realm riêng**, không cấp grant cho worker. Đây là thay đổi kiến trúc so với cách diễn đạt cũ, phải được ghi và đối chiếu bằng ADR ở Task 0; không coi quyền `manage-clients` của authority trong module realm là quyền theo tenant. Realm riêng làm giảm phạm vi ảnh hưởng, không cô lập các tenant trong realm.
- Phương án grant quyền cho worker bị loại: Keycloak có thể nhận grant/operation sau khi CRM thu hồi lease, và worker có thể thay đổi client ngoài intent. Phương án proxy kiểm tra DB trước/sau bị loại nếu không kiểm soát được request đã gửi, route, quyền quản trị provider và restore.
- Phương án được kiểm chứng là custody boundary với identity và đường mạng riêng; chỉ boundary được nắm provider credentials và gửi mutation. Boundary cần admission/cancel được lưu bền, khóa theo generation, quản lý thao tác in-flight và một thủ tục recovery độc lập. **Không được mặc định coi một service, timeout, TTL hoặc process restart là bằng chứng provider đã ngừng xử lý request.**
- Task 1 gồm local implementation và fixture thực. Identity/runtime profile thật, rollout và operation trên VPS vẫn thuộc Task 2; independent history/recovery tổng thể và restore drill thực thuộc Task 6. Không suy diễn Task 1 PASS thành Plan 2 hoặc P0 PASS.
- Trước khi bắt đầu, đọc handoff, `git status` và log; giữ nguyên mọi thay đổi chưa commit. Đi từng slice RED → GREEN → refactor → focused tests → commit nhỏ. Không chạy GitHub CI, push, full suite hoặc deploy theo chỉ đạo hiện tại. Không ghi secret, token, connection string hoặc payload nhạy cảm vào test log/handoff.
- Không mở gate, không enable client, không thực hiện giao credential hay thay trạng thái installation sang active trong Task 1. Mọi lỗi đóng có reason token và correlation. Tenant ID trong request chỉ là selector; authority luôn kiểm tra quan hệ trong DB.

## Bằng chứng hiện có và không có

- `IssuerAuthorityPreparation`, `IssuerAuthorityLeaseReader`, `InstallationIssuerIntentStore`, `InstallationPreparationRetirement` đã có lõi chưa đăng ký runtime. Tests thật từng kiểm tra mTLS, lease, disabled client, Vault, Keycloak, duplicate, lost ACK và retirement receipt; xem handoff theo commit, không xem đó là bằng chứng deploy.
- Test `CancellationReservationTests` ở `6891261` xác nhận xóa Vault metadata cho phép CAS=0 lại; xóa Keycloak client reservation cho phép tạo lại cùng UUID. Pin đọc trước/sau không ràng buộc từng provider request với engine. Không có bằng chứng Vault/Keycloak drain một request đang xử lý khi token/caller bị thu hồi.
- Các điều kiện cần làm rõ trước code production: exclusive custody có thực sự ngăn mọi đường ghi/đổi route/restore trong khoảng xét hay không; cách định danh và đối soát request đã được provider chấp nhận nhưng mất response; cách phân biệt provider history bị rewind. Nếu không thể trả lời bằng bằng chứng, Task 1 **chưa đạt**.

## Review focus

1. Request hợp lệ từ peer sai hoặc tenant/lease sai: không provider call, không rò thông tin tenant khác (Task 2, 5).
2. Approval, trust, caller hoặc credential bị thu hồi giữa DB commit và provider response: không phát hành kết quả verified sai; bảo toàn uncertain effect (Task 3–5).
3. Provider nhận POST nhưng response/DB COMMIT bị mất, request đến sau cancellation, process bị kill: retry không tạo effect có thể dùng hoặc chứng nhận hủy sớm (Task 3–4, 6).
4. Route đổi engine, metadata/client bị xóa, provider/ledger restore cũ hoặc witness unavailable: nhận diện hoặc không thể chứng minh thì pending, không tự nhận absence là an toàn (Task 0, 4, 6).
5. Header/body quá lớn hoặc malformed, mTLS hết hạn/CRL stale, profile/log drift: từ chối có correlation, không lộ credential (Task 5–6).

## Cấu trúc dự kiến

| Thành phần | File trách nhiệm |
|---|---|
| Quyết định và threat model | `docs/architecture/` ADR mới và `docs/operations/15-ISSUER-PERMISSION-AUTHORITY.md` |
| State machine và persistent intent | `src/Platform.Infrastructure/Integration/IssuerAuthorityPreparation.cs`, `InstallationIssuerIntentStore.cs`, migration mới dưới `src/Platform.Infrastructure/Persistence/Migrations/` |
| Ranh giới admission/custody | project/process riêng dưới `src/Platform.IssuerAuthority/` nếu feasibility được chứng minh; không gắn vào API công khai |
| Internal listener và protected profile | project authority ở trên, tái sử dụng validation trong `IssuerAuthorityLeaseReader.cs` |
| Provider adapters | `KeycloakClientProvision.cs`, `VaultKv2SecretStore.cs`, `InstallationPreparationRetirement.cs`; không tạo quyền cho worker |
| Chứng cứ | `tests/Integration/IssuerAuthorityRequestTests.cs`, `InstallationWorkerLeaseTests.cs`, `CancellationReservationTests.cs` và fixture/test mới cho boundary |
| Runtime/operations | `docs/operations/15-ISSUER-PERMISSION-AUTHORITY.md`, `docs/operations/14-INSTALLATION-LIFECYCLE.md`, handoff |

Tên file mới dưới đây là tên đích. Nếu thực tế cần đổi, ghi rõ trong handoff và giữ contract/interface tương đương. Không sửa file dirty ngoài phần cần thiết.

## Task 0 — Chốt thiết kế có thể kiểm chứng trước khi tạo runtime

**Files:** tạo `docs/architecture/2026-12-01-issuer-authority-custody-adr.md`; sửa `docs/operations/15-ISSUER-PERMISSION-AUTHORITY.md`; cập nhật handoff.

**Interfaces:** đầu vào là `tenantId, installationId, workId, leaseToken, operation=prepare, correlationId`. Worker không cung cấp realm, target UUID, scope, policy hay key. Đầu ra logic: `prepared_disabled`, `denied`, `reconciliation_required` kèm reason/correlation; không trả token hay credential.

- [ ] Liệt kê mọi principal có thể create/update/delete client Keycloak, sửa realm/mapper, ghi/xóa Vault metadata, thay mount/route, restore provider, sửa ledger và boundary. Phân biệt quyền fixture, production operator và quyền admin có thể vượt ranh giới. Nêu cụ thể một thao tác bị compromise sẽ ảnh hưởng tới tenant nào.
- [ ] Định nghĩa trong ADR state machine cho `(tenant, installation, generation, operation, provider, target fingerprint)`: `intent_recorded → admitted → result_unknown | observed → closing → closed`. `closed` chỉ được ghi khi admission đã đóng, toàn bộ thao tác đã admitted có terminal evidence, provider effect đã được xử lý và independent history đối soát; `result_unknown` không tự biến thành absent/closed.
- [ ] Chỉ rõ điểm tuyến tính hóa của admission và close, durable ledger và quyền ghi/đọc của từng login, rule khóa theo generation, identity bất biến của cluster/mount/realm, ai quản lý CA/routing và cơ chế bảo đảm các principal không thể bypass. Mô tả rõ request đã rời boundary, response mất, process chết, request provider chưa có bound thời gian: không được giả định nó đã dừng.
- [ ] Chỉ ra cơ chế thực thi thực tế cho từng provider: một cơ chế có thể chạy với phiên bản đã pin, hoặc extension/thiết bị ngoài CRM có transaction và durable fencing tại nơi mutation được áp dụng. Không ghi “provider sẽ kiểm tra fence” nếu chưa có API/implementation kiểm chứng được. Nếu cần provider extension hoặc thay contract/triển khai, ADR phải nêu migration, rollback và phạm vi ảnh hưởng; không import domain module vào CRM.
- [ ] Viết bảng 3 cột: bằng chứng hiện có / proof còn thiếu / test quyết định. Ghi rollout có giữ runtime off, rollback forward-only cho dữ liệu đã phát hành và thời điểm dừng. ADR ghi lựa chọn là đề xuất của plan, không mạo nhận đã được user phê duyệt.
- [ ] Kiểm tra lại code, schema và role hiện hành so với ADR. Nếu không xác định được một cơ chế có thể thực thi được với provider/custody hiện có, ghi rõ blocker; tiếp tục các kiểm thử fail-closed độc lập ở Task 2–3, nhưng **không** đánh dấu Task 1 xong hoặc triển khai mutation mới theo giả định.

**Exit:** ADR ghi được một cơ chế cụ thể và trust boundary có thể bị kiểm thử; nếu chưa, kết quả là **feasibility blocked**, không phải PASS. Documentation-only: `git diff --check`, cập nhật handoff, commit tài liệu của task nếu chỉ stage được file thuộc task.

## Task 1 — Chứng minh admission/close ở nơi áp dụng mutation

**Files:** `tests/Integration/IssuerRecipientFenceTests.cs`, fixture adapter tương ứng; chỉ tạo production boundary sau khi Task 0 có cơ chế cụ thể.
**Consumes:** state machine và identity từ ADR Task 0.
**Produces:** bằng chứng recipient-enforced cho `Admit(operation, generation, providerIdentity)` và `Close(generation)`; cả hai durable, phân biệt `closed`, `pending`, `unknown` và có correlation.

- [ ] RED: với hai session độc lập, giữ một mutation đã admitted **tại nơi recipient xử lý**, bắt đầu `Close`, xác minh close không được báo `closed` trong khi mutation chưa có terminal evidence. Thử cả mutation thắng và close thắng; sau close, mutation cùng generation bị recipient từ chối. Quan sát lock/queue và provider effect; chỉ `Task.WhenAll` không chứng minh overlap.
- [ ] RED: ngắt response sau khi recipient thực sự commit, retry cùng operation và retry khác payload/tenant/generation. Chỉ cùng operation và exact binding mới được đối soát; không lộ key và không tạo effect thứ hai. Xác nhận response bị ngắt sau commit bằng kênh độc lập.
- [ ] RED: kill process sau admission, trước send, sau send và sau provider commit. Restart chỉ báo closed khi chứng minh được kết quả của mọi operation; với outcome không xác minh được phải pending. Chạy hai instance và restart thật; không dùng fake clock/fixture kết quả làm bằng chứng provider.
- [ ] GREEN: triển khai đúng cơ chế từ Task 0; không giữ PostgreSQL transaction mở khi gọi provider. Có thể dùng lock để serialize admission/cancel trong một DB transaction ngắn, nhưng không dùng lock đó như bằng chứng đã drain HTTP sau khi transaction kết thúc.
- [ ] Chạy `PATH="$PWD/.local/ci-dotnet:$PATH" dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'FullyQualifiedName~IssuerRecipientFenceTests'`; xác nhận từng case được chọn, RED trước implementation và GREEN sau. Nếu test phải dùng provider extension, chạy extension thực và hai provider fixture thực; mock chỉ là unit test bổ sung.

**Exit:** bằng chứng bao phủ cả hai provider trên mechanism thực, hoặc Task 1 vẫn blocked. Không chấp nhận gate chỉ dựa trên timeout hoặc TTL.

## Task 2 — Authority request, identity và ranh giới quyền

**Files:** `IssuerAuthorityLeaseReader.cs`, `IssuerAuthorityPreparation.cs`, `tests/Integration/IssuerAuthorityRequestTests.cs`, `tests/Integration/InstallationWorkerLeaseTests.cs`; migration/role nếu thiếu.
**Consumes:** request shape Task 0.
**Produces:** `PrepareAsync` chỉ nhận request và peer mTLS đã xác thực; target/actor/approval/scope/generation lấy từ committed DB intent và cấu hình được bảo vệ.

- [ ] RED cho sai tenant, installation, work/lease, actor, cert, issuer, hết hạn hoặc CRL không có/cũ, approval/trust revoked, administrative target và extra JSON fields: kiểm tra zero provider calls, không đọc secret tenant khác và reason/correlation đúng. Kiểm tra revoke trước và sau chờ lock bằng hai DB sessions.
- [ ] GREEN: dùng lease/role hiện có, bổ sung đúng phần thiếu; authority DB login chỉ có functions cần thiết, worker không có provider credentials, grant policy hay direct table access. Kiểm tra bằng `has_*_privilege`, role membership, owner/BYPASSRLS và kết nối thực.
- [ ] Chạy `dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'FullyQualifiedName~IssuerAuthorityRequestTests|DisplayName~bound-module-preparation'` với `PATH="$PWD/.local/ci-dotnet:$PATH"`; ghi số test, RED/GREEN và commit.

## Task 3 — Durable intent, exact disabled preparation và retry

**Files:** `IssuerAuthorityPreparation.cs`, `InstallationIssuerIntentStore.cs`, `KeycloakClientProvision.cs`, migration nếu thiếu; `tests/Integration/InstallationWorkerLeaseTests.cs`.
**Consumes:** DB-derived request Task 2 và recipient boundary Task 1 cho mutation mới.
**Produces:** receipt duy nhất cho toàn bộ audience được phê duyệt, chỉ khi readback khớp exact intent và revalidation thành công.

- [ ] RED cho hai audience: thiếu/extra/duplicate, scope hoặc mapper lệch, thay approval/trust/lease sau provider response, nhắm admin client, client bật hoặc nhầm secret → không receipt, không kết quả success; assert client vẫn disabled và tenant khác không đổi.
- [ ] RED timeout trước và sau từng Vault CAS, Keycloak create/readback, từng DB COMMIT; concurrent requests và response thất lạc: same intent tối đa một receipt, không tự tạo secret mới sau kết quả không rõ, không giữ DB transaction qua network. Test proxy chỉ ngắt sau khi quan sát commit/response thực.
- [ ] GREEN: ghi intent trước I/O, dùng deterministic operation ID, exact binding và reconciliation; mọi effect không xác định trả `reconciliation_required` cùng correlation. Không bật client.
- [ ] Chạy focused `DisplayName~bound-module-preparation|DisplayName~bound-module-no-actions|FullyQualifiedName~KeycloakIssuerPermissionsTests`; báo từng filter và số test thật. Test grant bằng full admin chỉ bootstrap fixture, không phải chứng cứ production.

## Task 4 — Thu hồi, retirement và recovery ledger

**Files:** `InstallationPreparationRetirement.cs`, persistence migration/SQL, boundary của Task 1, `tests/Integration/InstallationWorkerLeaseTests.cs`, `tests/Integration/CancellationReservationTests.cs`.
**Consumes:** admission/close Task 1 và intent/receipt Task 3.
**Produces:** durable cancellation ledger và `closed` chỉ khi điều kiện Task 0 được chứng minh; nếu không là `reconciliation_required`.

- [ ] RED: chặn Vault write và Keycloak create đã admitted tại recipient; commit cancellation, thả cả hai theo từng thứ tự. Mọi effect thực được ghi nhận, client không usable; không ghi terminal trước khi chứng minh không còn late operation. Test cả chưa từng tới provider, bị timeout, commit reply bị mất và retry đồng thời.
- [ ] RED: xóa Vault metadata/client reservation, thay engine cùng route, restore ledger/CRM/provider về trước cancellation và đưa independent witness offline. `closed` bị từ chối nếu không có bằng chứng continuity; không tự sửa lịch sử. Kiểm tra exact provider identity và quyền thực, không chỉ giả lập boolean.
- [ ] GREEN: tách mutation intent, admission, quan sát và close; đối soát sau restart, giữ audit và correlation, không expose secret. Đường cleanup chỉ nhắm exact generation/provider. Nếu thiếu bằng chứng, giữ pending kể cả khi client hiện disabled hay metadata hiện không tồn tại.
- [ ] Chạy `dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'FullyQualifiedName~IssuerRecipientFenceTests|FullyQualifiedName~CancellationReservationTests|DisplayName~cancel-vault-write|DisplayName~cancel-client-create'` với SDK local; xác nhận số case và chạy riêng case restore thực.

## Task 5 — Listener nội bộ và composition bị khóa mặc định

**Files:** `src/Platform.IssuerAuthority/`, tests integration listener/profile mới, `docs/operations/15-ISSUER-PERMISSION-AUTHORITY.md`.
**Consumes:** Tasks 1–4; không xây listener mutation hoạt động nếu Task 1 chưa có proof thực.
**Produces:** process fixture có endpoint nội bộ `POST /internal/v1/issuer-preparations` dùng HTTPS/mTLS, body JSON tối đa 2048 bytes, một request/response với request shape Task 0. Đây là internal interface mới; ghi vào ADR, không tự coi là public contract.

- [ ] RED: listener thực từ chối thiếu/sai/revoked/expired peer, CA sai, CRL thiếu/cũ, body quá 2048 bytes, duplicate/unknown fields, operation khác `prepare`, request bị cắt, timeout, sai method/path; handler không chạm DB/provider khi peer hoặc framing không hợp lệ. Không chấp nhận fingerprint do body/header cung cấp.
- [ ] GREEN: listener xác thực peer từ TLS connection, revalidate certificate và enrollment tại các điểm mutation cần thiết; bounded concurrency/time/body, profile file được bảo vệ, PostgreSQL VerifyFull và role tự kiểm tra, origin/TLS provider pin. Result chỉ có outcome/reason/correlation; lỗi trước và sau effect phân biệt denied/unknown. Không log token, secret, body hay connection string.
- [ ] RED/GREEN: profile thiếu/sửa, certificate/CRL hết hạn lúc xử lý, provider outage và shutdown/restart: không trả success sai, pending được khôi phục. Chạy process riêng với client TLS thật và provider thật, không chỉ gọi method trực tiếp.
- [ ] Chạy `dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'FullyQualifiedName~IssuerAuthorityListenerTests|FullyQualifiedName~IssuerAuthorityRequestTests'`; kiểm tra không có test bị skip. Không đăng ký process vào stage trong task này.

## Task 6 — Review, vận hành và exit Task 1

**Files:** `docs/operations/15-ISSUER-PERMISSION-AUTHORITY.md`, `docs/operations/14-INSTALLATION-LIFECYCLE.md`, handoff và plan gốc.

- [ ] Chạy các filter Tasks 1–5, kèm `FullyQualifiedName~KeycloakIssuerPermissionsTests` và issuer cases liên quan trong `InstallationWorkerLeaseTests`. Ghi từng command, count PASS/FAIL/SKIP và commit; test được chọn zero là FAIL. Không full suite/CI.
- [ ] Review từ đầu luồng: worker không có Keycloak admin hoặc Vault authority credential; authority không nhận trusted target từ request; realm-wide quyền authority và thủ tục custody được nêu rõ; không network trong DB transaction; từng closed error có reason/correlation; không leak dữ liệu; schema/RLS/role, migration và rollback an toàn.
- [ ] Lập ma trận evidence: tenant/actor/lease/trust, exact client/scope, disable/revocation, late request, lost ACK, simultaneous requests, privilege escalation, provider outage, provider identity/restore. Mỗi dòng phải có tên test và kết quả, hoặc `CHƯA ĐẠT` cùng blocker.
- [ ] Runbook ghi identity/role, bootstrap, certificate/CRL, token refresh, provider custody và route, shutdown/restart, unknown-effect reconciliation, forward fix, audit và điều kiện gate đóng. Nếu có historical intent không thể gán pin hoặc đọc lại, nêu quy trình quarantine; không tự backfill như bằng chứng.
- [ ] Task 1 chỉ PASS khi boundary thực của Task 1, authority process fixture thực, exact provider behavior và thu hồi/đối soát qua crash đều đạt. Nếu production custody hoặc recovery phụ thuộc Task 2/6, ghi riêng điều kiện vận hành chưa đạt; không gọi Task 1 hoàn tất nếu điều kiện cốt lõi của Task 1 chưa chứng minh. Không mở gate hoặc khai báo remote acceptance.
- [ ] Ghi handoff `docs/handoff/YYYY-MM-DD-wave-3-plan-2-handoff.md`: objective, decisions/ADR, changed files, commit/dirty state, thực tế test, blocker và bước kế tiếp. Chỉ cập nhật checkbox hoàn thành khi có bằng chứng tương ứng.
