# Direct credential restore fence

This is a manual recovery control for the optional direct credential worker and credential API. It does not detect a jointly rolled-back PostgreSQL and OpenBao snapshot. Credential API operations require a valid grant and an initialized worker; otherwise they fail closed. Production use also depends on an official patched OpenBao image and completion of the remaining security and acceptance checks.

Run one worker container with a non-root UID, all Linux capabilities dropped and `no-new-privileges`. Before that container starts, a trusted host root administrator creates a dedicated root-owned directory on the host's ephemeral tmpfs (for example, under `/run`) and one root-owned regular file named `lock` with mode `0644`. The directory must not be writable by the container or other untrusted users. Bind-mount that same directory read-only into the CRM container and configure `DirectCredentials:Worker:Enabled=true` and `DirectCredentials:Worker:FenceDirectory` to the container path. The lock file and directory must keep the same inode for the lifetime of every worker that can access them. Never unlink, replace, remount, restore or recreate either while a worker may be running. After a host reboot, stop all old workers before creating new runtime state. Restrict the Docker socket and host root access to trusted administrators.

The worker logs a public `Challenge` with `DIRECT_RESTORE_FENCE_REQUIRED` and waits; the challenge is new on every process start. If initialization fails after a grant, it logs `DIRECT_WORKER_INITIALIZATION_RETRY_REQUIRED`, releases the shared lock and retries; repair the underlying database or protected files without restarting the process. A missing or invalid grant closes the worker without stopping other CRM routes. Only one challenged worker at a time is supported by the single `grant` file; coordinate separately before running multiple instances.

Before issuing a grant, the administrator must establish independently that neither store was restored since the last trusted state, or complete the offline direct-credential quarantine and reconciliation. Keep the supporting evidence outside both PostgreSQL and OpenBao backups. Verify the worker process and challenge, and verify that the host and container paths refer to the same tmpfs directory and lock inode. If continuity or evidence is uncertain, do not grant access.

The administrator must acquire an exclusive `flock` on the existing host lock **before** removing a grant or starting any restore, and hold it continuously through both store restores, `infra/openbao/quarantine-restored-direct-credentials.sql`, reconciliation, validation and any new grant. Every participant must use the same lock; stopping the CRM worker is required if the lock identity cannot be verified. Never restore the fence directory from backup. The lock serializes only operations that follow this protocol; privileged administrators must not bypass it.

For example, in a trusted root shell, after verifying the existing lock and independent evidence:

```sh
exec 9</run/crm-direct-fence/lock
flock -x 9
rm -f /run/crm-direct-fence/grant
# Perform any required offline restore, quarantine, reconciliation and validation here.
# Set CHALLENGE to the current worker's public challenge and EVIDENCE_ID to a
# 64-character lowercase hexadecimal identifier for independently reviewed evidence.
printf 'crm-direct-restore-v1\n%s\n%s\n' "$CHALLENGE" "$EVIDENCE_ID" > /run/crm-direct-fence/grant
chown root:root /run/crm-direct-fence/grant
chmod 0644 /run/crm-direct-fence/grant
flock -u 9
exec 9<&-
```

The evidence identifier is an operator label: the application does not validate the underlying evidence. A fresh process challenge requires a fresh explicit grant. If any restore or quarantine step fails, leave the grant absent and the worker fenced. The credential API holds the worker's shared lock through authorization, PostgreSQL and OpenBao operations; any future credential consumer must do the same and pass an integrated restore-versus-in-flight-provider test.

The credential API uses the existing `ConnectionStrings:Platform` application role for authorization and reservations. The worker's `DirectCredentials:Worker:DatabaseFile` must contain a separate, validated least-privilege worker login. Configure distinct OpenBao AppRoles using `ReaderRole`, `ReaderRoleIdFile`, `ReaderWrapperFile`, `WriterRole`, `WriterRoleIdFile`, `WriterWrapperFile`, `CleanupRole`, `CleanupRoleIdFile`, and `CleanupWrapperFile` under `DirectCredentials:Worker`. Give the reader only KV data read, the writer only KV data create, and the cleanup role only the required KV destroy permission for the intended direct credential paths. The role IDs and wrappers must be separate, owner-only files readable by the CRM UID; wrappers are short-lived and require operator reissue. The existing `FingerprintFile`, `BaoOrigin`, `AuthorityFile`, `IntervalSeconds`, and fence configuration are also required. Never put values or tokens into logs or source control. When the writer configuration is absent, recovery can still run, but credential API routes stay unavailable. The authenticated connection UI uses these fenced credential routes; receiving events and delivering actions are separate work.

Outbound credential tests are disabled for every destination unless a trusted operator configures `DirectCredentials:Worker:ProbeProfiles` (Docker environment: `DirectCredentials__Worker__ProbeProfiles`) before the worker starts. Use semicolon-separated canonical HTTPS origin and fixed absolute path pairs, for example `https://api.example.com /health;https://other.example.com /status`. Approve only GET endpoints known to be read-only: URL syntax cannot guarantee that an external system has no side effects. Tenant input cannot select the path or headers. Without a matching profile the API returns an unavailable test result without reading the credential or contacting the destination. Changes require restarting the worker and obtaining a new restore grant.

The worker also fixes the Platform database connection at initialization so authorization, binding reads and probe locks use the same database. Restart the worker and repeat the restore-grant procedure after changing that connection; a live configuration reload does not move credential operations to a different database.

Private IPv4 destinations are denied unless the operator separately sets `DirectCredentials:Worker:ProbePrivateNetworks` (Docker: `DirectCredentials__Worker__ProbePrivateNetworks`) to an origin-bound RFC 1918 CIDR, for example `https://api.example.com 10.40.8.0/24`; multiple entries use semicolons. Public DNS and every resolved address are still checked, and loopback, link-local and mixed forbidden answers remain denied. Trust this setting only to an operator who controls container configuration and network policy. The test sends at most one GET with the saved API key, rejects redirects and enforces a five-second HTTPS deadline and 16 KiB body limit. The local HMAC test reports only CRM-side readiness. Neither test activates an event or action grant.
