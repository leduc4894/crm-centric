# P0 recovery/incident runbook baseline

Đây là procedure thiết kế, chưa được diễn tập. Trước public production, operator phải bổ sung environment inventory, owner/on-call, backup storage/key references và lệnh deploy/restore theo IaC thực tế; không đưa secrets vào repo/logs. Runtime tests RT-REC/RT-DR/RT-OBS trong acceptance matrix vẫn OPEN.

## Network outage / worker crash
1. Xác định tenant/installation bị ảnh hưởng qua lag, DLQ và redacted traces. Core readiness không phụ thuộc module health; không tắt toàn CRM chỉ vì module offline.
2. Kiểm tra accepted inbox/outbox đã commit, lease expiry, retry next_at và quota. Không sửa payload/ID hoặc xóa queue để làm dashboard xanh.
3. Khôi phục endpoint/credential đúng binding; thử health và một synthetic event ở test tenant. Cho worker retry bằng lease mới; receiver dedup cùng action identity kể cả crash-after-send.
4. DLQ replay qua authorized API với reason, giữ inbox/execution/action IDs. Schema/auth conflicts cần remediation trước replay. Đối chiếu counts: accepted = pending+unmatched+processing+succeeded+terminal, không đánh rơi status.
5. Lưu evidence offline ≥30min, reconnect, queue drain và one-logical-effect SQL/receiver assertions.

## Credential compromise / security incident
1. Operator ghi incident ID/correlation và phạm vi đã xác minh; disable installation, revoke compromised webhook/OAuth keys ngay, không chờ overlap.
2. Ngăn claim/send mới, invalidate panel cache; ghi nhận HTTP đã in-flight có thể hoàn tất. Bảo toàn redacted audit/backup, không export raw PII vào ticket.
3. Kiểm tra credential binding, tenant access và action receipts; xử lý containment theo phạm vi thực tế. Tenant suspect request trước auth không được dùng để gán ownership.
4. Cấp fresh credentials qua secret manager, verify publisher/snapshot/scopes/challenge; operator re-enable có audit. Không tự replay toàn bộ terminal/skipped work.
5. Post-incident ghi exposure window, effects, remediation và test tái hiện; communications/privacy escalation theo policy tổ chức trước production.

## Backup / restore drill (isolated environment, hàng tháng)
1. Chọn synthetic fixture có tenants A/B, memberships, links, immutable rule revisions, accepted events, pending/DLQ và remote action receipts. Ghi timestamp các committed markers và expected effects.
2. Xác minh backup full + WAL archive ≤15min lag, integrity, encryption-key restore và retention; backup phải bao gồm inbox/dedup tombstones, registry snapshots, rule/action state, audit. DemoModule DB/outbox/action ledger cũng có backup policy riêng; không shared DB.
3. Ghi incident start time; cô lập môi trường đích khỏi production egress. Restore full+WAL tới recovery target; xác minh actual last recoverable marker. Mặc định giữ API read-only và outbound workers paused.
4. Kiểm tra schema version, RLS/app role (không dùng migration role cho smoke), tenant isolation, links, secrets references và IdP binding. Không dùng credential restore cũ nếu đã revoked sau backup; revalidate against current secret manager revocations.
5. Tính RPO = incident reference time − latest recovered committed marker; RTO = validated service restoration time − incident start. Đạt ≤15min/≤4h bằng số đo, không dựa backup schedule.
6. Lập uncertain interval giữa restore point và sự cố. Inbox/action IDs có thể mất ở interval này: KHÔNG tự replay rồi tạo IDs mới. Reconcile sender outboxes và authoritative receiver receipts/audit để phục hồi original inbox/rule/action identities/outcomes. Nếu không xác định chắc action đã có effect hay chưa, quarantine và manual review; không retry bằng key mới. Receiver không được prune idempotency ledger trước khi recovery window đóng.
7. Retry work đã xác minh bằng original IDs/keys; thử crash-after-send và duplicate cả trước/sau restore point. Assert không duplicate logical effects; unknown/quarantined work phải hiện rõ, không tính là recovery hoàn chỉnh.
8. Chỉ bật writable traffic/outbound sau counts reconciliation, tenant/security checks và hết unresolved accepted-work gaps thuộc recovery gate. Lưu commands redacted, versions, RPO/RTO, SQL/receiver assertions và artifact paths. Drill fail hoặc gap chưa resolve = NO GO.

## Migration/rollback
Expand schema trước, test prior-version fixture, backfill/check constraints rồi deploy compatible readers/writers. Khi lỗi, pause dispatch nếu contract incompatible, rollback image chỉ khi schema còn compatible; destructive changes dùng forward-fix/restore procedure đã diễn tập. Không sửa trực tiếp audit/inbox để giả completion. Secret rotation/revocation không bị undo bởi application rollback.

Tenant lifecycle migration giữ trạng thái membership nội bộ `active`/`inactive`; membership API ánh xạ `inactive` thành `revoked` và ngược lại. Chỉ rollback binary khi phiên bản đích hiểu cùng biểu diễn lưu trữ. Migration từ chối downgrade khi `audit.entries` có dữ liệu. Khi cần khắc phục, giữ audit nguyên vẹn, sao lưu và kiểm tra khả năng restore, sau đó ưu tiên forward-fix; không xóa audit để ép downgrade. Chỉ thực hiện khôi phục dữ liệu theo quy trình backup/restore đã kiểm chứng và kiểm tra isolation trước khi mở ghi trở lại.

Audit lifecycle nằm trong cùng transaction với thay đổi tenant hoặc membership;
không coi mutation thành công nếu transaction hoặc ghi audit thất bại. Backup và
retention phải bao gồm `audit.entries` theo chính sách lưu trữ của tổ chức; hiện
chưa có job xóa hay thời hạn retention tự động được triển khai. Hạn chế quyền đọc
backup, bảo toàn tính toàn vẹn và kiểm tra khả năng restore trước khi thay đổi schema.
Audit không thay thế đối chiếu trạng thái sau sự cố hay một restore drill thực tế.

Các cập nhật role/status membership lấy advisory lock theo tenant trước khi xác minh actor, rồi ghi thay đổi và audit cùng transaction. Thu hồi chờ request đã được xác minh và giữ khóa hoàn tất; request sau khi thu hồi commit bị từ chối. Deadlock hoặc serialization failure được rollback toàn bộ và thử lại tối đa hai lần trước khi commit; kết quả commit không chắc chắn không được tự thử lại. Các đường ghi tương lai phải tuân theo cùng giao thức khóa.

### Roll back an empty installation provenance migration

With installation work paused, downgrade from `20261201016000_ManifestProvenance` to `20261201015000_StageManifestRelease` only while the proof table is empty. The migration preserves the prior staging grantees by role OID and restores EXECUTE only to a prior grantee that still holds a direct wrapper EXECUTE grant. Populated proof history requires a forward fix.

A database originally upgraded by the migration in commit `3930d1f` has no `integration.staging_rollback_roles` inventory. For that historical case, independently verify the runtime role against the previous release configuration and current authorization records. After the EF downgrade, execute the following in psql as the staging-function owner with `prior_runtime_role` set to that role name. The role receives only EXECUTE on the exact legacy function. Verify that the first result is true and the PUBLIC result is false before resuming work.

```sql
SELECT format('GRANT EXECUTE ON FUNCTION platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid) TO %I', :'prior_runtime_role') \gexec
SELECT has_function_privilege(:'prior_runtime_role','platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid)','EXECUTE') AS runtime_execute,
       has_function_privilege('public','platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid)','EXECUTE') AS public_execute;
```
