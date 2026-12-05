# Wave 3 Plan 1 — Thiết kế và đối chiếu contract

> **2026-12-03 scope update:** [ADR-027](../../architecture/17-ADR-027-DIRECT-INTEGRATION-ACCEPTANCE.md) thay gate DemoModule bằng direct-connection E2E; các bước đối chiếu bên dưới phản ánh baseline lịch sử, không yêu cầu tạo DemoModule. Compatibility và security vẫn áp dụng.

> **For agentic workers:** REQUIRED SUB-SKILL: dùng `superpowers:executing-plans` theo từng task; checkbox `- [ ]` theo dõi tiến độ. Một coding agent tại một thời điểm theo AGENTS.md.

**Goal:** Có thiết kế Wave 3 và bộ đối chiếu contract/acceptance đủ cụ thể để viết Plan 2–6 theo TDD, không âm thầm thay đổi cam kết P0 đang có.

**Architecture:** CRM giữ tenant/RBAC, nhận event qua boundary API, lưu bền vững trước ACK và xử lý bất đồng bộ; hệ thống ngoài độc lập. Plan này thiết kế và kiểm chứng contract, chưa xây kết nối, worker hay ứng dụng mô phỏng. Tách contract hiện hành khỏi đề xuất, chỉ ban hành thay đổi khi tương thích hoặc có ADR/migration/consumer review theo quy định.

**Tech Stack:** OpenAPI 3.1, JSON Schema 2020-12, Python unittest và contract tooling đã pin; .NET 10/PostgreSQL/Testcontainers cho các plan runtime sau.

**Nguồn:** [roadmap Wave 3](../../roadmap/01-BACKLOG.md), [event architecture](../../architecture/05-EVENTS-SYNC-AUTOMATION.md), [webhook v1](../../contracts/WEBHOOK-PROTOCOL.md), [module callbacks](../../contracts/MODULE-CALLBACKS.md), [ADR-018](../../architecture/08-ADR-018-P0-CONTRACT-BASELINE.md), [acceptance matrix](../../engineering/03-ACCEPTANCE-MATRIX.md), [PRD](../../product/01-PRD-MVP.md), [handoff](../../handoff/2026-12-01-wave-3-branch-handoff.md). Roadmap là hướng mới chưa thay thế các contract và acceptance cũ.

## Global Constraints

- Không triển khai runtime trong Plan 1. TDD cho contract: viết consumer test có ý nghĩa → chạy RED vì thiếu hành vi/contract dự kiến → cập nhật contract được phép → chạy GREEN → refactor. Không dựng test chỉ khẳng định tài liệu tồn tại; với phần chỉ phân tích, dùng review/traceability thay test giả.
- Mỗi plan chỉ chạy test local liên quan, gồm contract/security/consumer nếu có liên quan; full suite và GitHub CI để Plan 7. Test runtime về sau dùng PostgreSQL thật/Testcontainers.
- Không tự đổi API v1, schema hoặc điều kiện P0. Breaking diff cần ADR, migration/rollback và consumer tests; approval cho thay đổi được yêu cầu theo quy định dự án, không suy diễn từ yêu cầu viết plan. Nếu chưa có quyết định thì ghi OPEN và dừng phần phụ thuộc; vẫn hoàn thành phân tích độc lập.
- Module ngoài API-only, độc lập deployment, không shared DB/project CRM. Contact khác Identity User; tenant/scope từ binding đáng tin, không từ payload. Không tự link/merge theo email.
- Inbound/outbound credential tách biệt, bảo vệ SSRF/replay; không log credential, token hoặc payload nhạy cảm. Mọi error path đóng phải có reason token và correlation ID. Không đưa secrets vào fixture.
- At-least-once; durable before ACK, idempotency ở mỗi boundary; không gọi external side effect trong DB transaction. Mutation contact giữ ETag/version, audit và tenant. Không tuyên bố exactly-once.
- Security FAIL/deferred, actual-base `SECURITY_REVIEW_REQUIRED`, Wave 2/P0 OPEN; không đổi verdict, xóa history, bỏ acceptance hay xem fixture như runtime proof. Giữ `wave-3-reserve` và stash.

## Review Focus

1. Credential hợp lệ nhưng payload/source/tenant bị giả: chỉ verified binding cấp tenant và scopes; mô tả test thuộc Plan 2–3 (Task 2, 4).
2. Hai lần cùng event ID khác bytes hoặc hai connection khác nhau cùng ID: phân biệt conflict và scope dedup, có test contract và runtime rõ ràng (Task 3–4).
3. Commit thành công nhưng mất ACK, receiver thành công rồi timeout: giữ identity ổn định và reconciliation/retry an toàn, không hứa exactly-once (Task 2, 4).
4. Subject chưa link hoặc contact bị thay thế, stale version: review queue, không tự gộp theo email; xử lý conflict và audit đúng (Task 2, 4).
5. Endpoint đổi DNS/redirect vào mạng cấm, secret bị revoke hoặc work chưa hoàn tất khi retention chạy: fail closed, lưu đủ dữ liệu để recovery (Task 2, 4).

## File map và deliverable

- Tạo `docs/superpowers/specs/2026-12-01-wave-3-connections-events-design.md`: thiết kế đề xuất, trạng thái quyết định, interface/lifecycle và kiểm thử dự kiến.
- Tạo `docs/engineering/18-wave-3-contract-acceptance-reconciliation.md`: bảng traceability, diff và review; phân biệt contract đang có, đề xuất và acceptance OPEN.
- Có thể sửa `docs/product/01-PRD-MVP.md`, `docs/roadmap/01-BACKLOG.md`, `docs/engineering/03-ACCEPTANCE-MATRIX.md` để liên kết đề xuất, không ghi đè điều kiện hiện hành. Chỉ sửa normative contract/ADR sau khi có quyết định và quyền phù hợp.
- Nếu được phép thay contract: sửa `docs/contracts/` theo diff đã duyệt, thêm test consumer có nghĩa tại `tests/Contract/test_wave3_contract.py`, fixtures synthetic trong `tests/Contract/fixtures/`, regenerate SDK nếu OpenAPI đổi. Đường dẫn và test chính xác chốt trong mục diff trước RED; không sửa generated thủ công.
- Cập nhật `docs/handoff/2026-12-01-wave-3-branch-handoff.md` với evidence thực, blockers và bước kế tiếp.

## Task 1: Chụp baseline và phân loại xung đột

**Files:** tạo `docs/engineering/18-wave-3-contract-acceptance-reconciliation.md`; đọc các nguồn trong header và `docs/contracts/crm-api.openapi.yaml`, `cloud-event.schema.json`, `module-manifest.schema.json`, `docs/examples/01-E2E-DEMOMODULE.md`.

- [ ] Chạy `git status --short --branch`, `git log -1 --oneline`, `git rev-parse origin/main`; ghi SHA candidate và base thực đang dùng, không fetch/push. Xác nhận handoff và giữ mọi thay đổi có sẵn.
- [ ] Lập bảng US-05→US-12, RT-HOOK/EVT/MOD/SSRF/LINK/REC/PANEL/SSO/E2E/DR và NFR audit: nguồn, yêu cầu hiện hành, liên hệ roadmap mới, owner Plan 2–7, trạng thái OPEN/evidence. Không ghi là đã thay thế chỉ vì roadmap đề xuất.
- [ ] Liệt kê từng khác biệt: manifest/publisher trust/registry, SSO/panel, remote DemoModule so với connection/catalog và Trading/LMS, installation binding/source với connection identity, webhook protocol, callback/outbound, automation Wave 4 và restore Wave 5. Đánh dấu retain / đề xuất thay / chưa quyết định; nếu đề xuất bỏ hoặc thay acceptance hiện hành, ghi quyết định cần có và không đóng điều kiện cũ.
- [ ] Review bằng cách lần theo từng dòng matrix tới nguồn và chủ sở hữu: mọi yêu cầu cũ phải có owner hoặc blocker rõ ràng; không có trạng thái PASS mới. Đây là review tài liệu, không claim TDD hay runtime test.

## Task 2: Thiết kế các boundary và failure semantics

**Files:** tạo spec đã nêu; dùng bảng Task 1. **Produces:** design proposal versioned và danh sách quyết định OPEN làm đầu vào Tasks 3–5.

- [ ] Viết mục tiêu, non-goals, giả định và ít nhất hai phương án thực tế cho connection/catalog so với module v1; nêu trade-off, đề xuất và cách giữ tương thích, không tự coi phương án là được duyệt. Nêu rõ việc thay đổi DemoModule/SSO/publisher trust cần quyết định riêng.
- [ ] Mô tả interface và trust boundary: credential inbound/outbound, binding tenant/scope/source/connection, cấp/rotation/revoke, secret reference, RBAC/audit; catalog version và pinned schema, policy bảo vệ endpoint/DNS/redirect. Chốt những lựa chọn chỉ khi có căn cứ; các điểm chưa được quyết định ghi OPEN, không tạo credential thật.
- [ ] Mô tả event envelope, HTTP request/response, giới hạn, byte signing, timestamp, status và reason token theo webhook v1 hiện hành. Nếu muốn sửa, ghi diff đề xuất riêng thay vì thay v1. Định nghĩa identity/dedup và giao dịch inbox + work; duplicate cùng/khác hash, commit/ACK unknown, retention/tombstone và offline/retry.
- [ ] Định nghĩa mapping `(tenant, connection, external entity type, external ID)` và cách resolve contact, unmatched/review, tenant kiểm lại, provenance timeline, race và chính sách ETag/no-op. Mô tả việc link do người có quyền thực hiện, không tự gộp email.
- [ ] Mô tả outbound durable request/action identity, transaction boundary, receiver idempotency capability, response/timeout không rõ kết quả, lease/retry có giới hạn/DLQ/replay, trạng thái admin và lý do. Không giả định mọi receiver hỗ trợ idempotency.
- [ ] Mô tả lifecycle disable/revoke/in-flight, metrics/audit/correlation không chứa secrets, threat cases và phương án migration/rollback có dữ liệu đã accepted. Phân biệt delivery capability Wave 3 với rule engine/UI Wave 4.
- [ ] Thiết lập bảng test cho từng failure case Review Focus: test name dự kiến, input/assertion, level, owner plan và evidence cần có; bao gồm ±300/301s, header trùng, 256 KiB, UTF-8, rotation/revoke, 100 concurrent duplicates, hai installation cùng ID, outage 30 phút, tenant A/B và commit/ACK failure. Ghi crash/restore Wave 5; không claim pass.

## Task 3: Consumer tests RED → contract GREEN khi được phép

**Files:** `tests/Contract/test_wave3_contract.py`, synthetic fixtures, contract/SDK cụ thể chỉ khi Task 1–2 xác định được diff. **Consumes:** quyết định contract đã được duyệt; **produces:** test consumer và contract tương ứng, hoặc blocker có bằng chứng nếu chưa được duyệt.

- [ ] Trước khi sửa, lập bảng từng thay đổi: file/JSON pointer hoặc operation, consumer cũ/mới, mức tương thích, ADR và migration/rollback, test độc lập và base SHA. Nếu chưa biết tính tương thích, chạy gate thực tế và ghi UNKNOWN/FAIL theo output, không tự kết luận compatible. Với breaking diff, không áp dụng trước khi ADR và migration được duyệt; ghi blocker và tiếp tục Task 4–5.
- [ ] Với từng thay đổi đã được phép, thêm test consumer đầu tiên xác định chính xác input, output và rejection; dùng pinned schema/tooling, synthetic data. Chọn test theo diff thực tế, ví dụ nếu thêm một event type thì assert fixture hợp lệ, thiếu subject bị từ chối và v1 consumer không diễn giải version mới như v1. Không giả định event type, endpoint hay credential chưa được thiết kế.
- [ ] Chạy `.venv/bin/python -m unittest discover -s tests/Contract -p 'test_wave3_contract.py' -v`; ghi tên test, failure và nguyên nhân thiếu contract. Nếu đỏ vì môi trường, import hoặc test sai thì sửa trước; không tính là RED hợp lệ.
- [ ] Áp dụng contract nhỏ nhất đã được duyệt, không ghi đè baseline hoặc fixture hiện hành; nếu OpenAPI đổi, chạy `python3 scripts/contracts/generate.py` theo toolchain pin rồi kiểm tra diff generated. Chạy lại lệnh test trên, yêu cầu tất cả PASS, sau đó refactor và chạy lại.
- [ ] Chạy test consumer hiện hữu liên quan đến phần đã đổi; với webhook chạy `.venv/bin/python -m unittest discover -s tests/Contract -p 'test_protocol_fixtures.py' -v`; với schema/envelope chạy `.venv/bin/python -m unittest discover -s tests/Contract -p 'test_contracts.py' -v`. Với OpenAPI/SDK đổi, chạy `python3 scripts/contracts/check.py` và consumer tương ứng trong `tests/ClientConsumers/`; ghi exit/status, không chạy full suite.
- [ ] Nếu có contract diff, chạy `python3 scripts/contracts/compatibility.py --base-ref <actual-base-sha>` với SHA đã ghi ở Task 1, không dùng giả định từ handoff. Ghi đầy đủ verdict, phạm vi, test consumer cũ/mới, ADR, migration/rollback và kết quả thực; `SECURITY_REVIEW_REQUIRED` hoặc FAIL không được đổi thành PASS. Nếu không có diff, ghi NOT RUN và lý do.

## Task 4: Traceability và phân bổ plan thực thi

**Files:** spec, reconciliation matrix; liên kết roadmap/PRD/matrix nếu cần.

- [ ] Gán từng invariant và RT ID cho Plan 2–7, ghi test local dự kiến và dependency. Plan 2 connection/catalog; 3 inbound; 4 mapping/timeline; 5 outbound; 6 simulated systems/operator flows; 7 exit. Nếu contract cần thay đổi, dependency là quyết định và consumer gate từ Task 3, không cho plan sau bỏ qua.
- [ ] Đối chiếu các yêu cầu liên ngành: authentication trước tenant query; inbox/work atomic; unique DB thay check-then-insert; open-work retention; SSRF tại connect và delivery; worker tenant/replay; stable outbound identity; rollback sau accepted work; ETag và audit; remote DemoModule, SSO và restore vẫn OPEN nếu chưa có quyết định thay thế hợp lệ.
- [ ] Với mỗi yêu cầu, chỉ định test RED dự kiến và assertion ở plan sở hữu, phân biệt contract fixture, PostgreSQL integration, process/host độc lập và restore drill. Tài liệu không được coi là runtime evidence. Nêu test security có liên quan phải chạy local trong từng plan; full suite/GitHub CI ở Plan 7.
- [ ] Nếu một requirement chưa có chủ sở hữu hoặc phụ thuộc quyết định chưa có, đánh dấu blocker rõ ràng; không công bố Plan 1 ready for implementation cho phần đó.

## Task 5: Review, evidence và handoff

**Files:** spec, matrix, handoff và các file contract/test thực sự thay đổi.

- [ ] Tự review spec theo từng nguồn: kiểm đầy đủ scope, traceability, consistency interface/type, negative paths, migration/rollback và Review Focus. Ghi các quyết định cần người dùng duyệt kèm phương án và hệ quả; không đặt câu hỏi đã có câu trả lời trong repo.
- [ ] Chạy `git diff --check` và, với file mới chưa tracked, `git diff --no-index --check /dev/null <path>`; lệnh no-index có thể trả 1 vì có diff, chỉ xem lỗi whitespace trong output. Chạy các test local đúng Task 3 nếu thực sự có thay đổi contract. Ghi từng command và kết quả thực; full suite/GitHub CI NOT RUN để Plan 7.
- [ ] Cập nhật handoff: objective, file, nhánh/SHA, thay đổi chưa commit, quyết định/approval, test RED/GREEN hay NOT RUN, actual-base verdict, blockers và next steps. Không claim runtime, Wave 3 hay P0 pass. Chỉ commit nhỏ, reviewable nếu được phép và không commit thay đổi của người khác.
- [ ] Trình spec + matrix + contract diff (nếu có) để review; chỉ viết Plan 2 chi tiết sau khi các quyết định cần cho Plan 2 đã được chốt. Nếu thiếu approval cho breaking change, dừng riêng phần đó và báo rõ.
