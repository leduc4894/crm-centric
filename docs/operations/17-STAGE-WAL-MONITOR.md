# Independent demo backup monitor

The prepared monitor runs on a Cloudflare Workers cron outside the CRM VPS. A five-minute producer on the VPS reads PostgreSQL archive statistics, the WAL queue, free space on the PostgreSQL data filesystem and the last successful full backup reported by pgBackRest against the configured backup repository. It sends a signed observation over HTTPS. The Worker stores the newest valid observation in a dedicated private monitoring bucket. It can evaluate that observation and contact enabled recipients while the VPS or operator workstation is offline. The Worker has no backup-bucket binding, database credentials or encryption key.

## Thresholds pinned in the Worker

| Check | Attention required |
|---|---|
| Heartbeat | Missing, invalid, older than 15 minutes, or over 30 seconds ahead of the monitor clock |
| Check/backup jobs | Both timers must be loaded, active, persistently enabled and point to their expected service. A failed or unproven service result, a check completion older than 15 minutes, or a backup job completion older than 30 hours raises attention. |
| Full backup | Missing or older than 30 hours |
| Archived WAL | Missing, older than 15 minutes, or the last archive attempt failed after the last success |
| Backlog | At least 32 pending WAL archive files |
| Disk | Less than 10 GiB available on the data filesystem |
| Repository | Stage cannot read healthy pgBackRest stanza information, or the Worker cannot read its monitoring bucket |

The producer and monitor run every five minutes. A stopped producer can take up to about 20 minutes to trigger notification, subject to actual cron execution. Archive age is meaningful because the separate stage archive check actively switches WAL. Repository metadata alone cannot establish that every historic segment remains restorable. Continue periodic isolated PITR drills.

## Job and repository identity

The v2 signed observation carries actual systemd process exit timestamps, the enabled/active timer state and a repository profile identifier. An ordinary WAL switch cannot refresh the check job. An operator running pgBackRest directly cannot refresh the backup service. A successful inactive oneshot must have a populated invocation ID, normal process exit, status zero and a positive completion timestamp. A running job can use its most recent observed success on this boot only for the bounded job runtime and the original freshness limit. Missing evidence, failed jobs, wrong units and disabled timers produce attention. After reboot or a never-run backup service, expect an unproven job until an actual successful completion. The producer keeps only the last observed success in the root-only StateDirectory. A clock rollback or failed/unknown sample does not mint a completion.

Place the expected profile in the root-owned 0600 file /etc/crm-wal-monitor/backup-profile.json with exactly configSha256 and operationSha256 (64 lowercase hexadecimal characters each) and systemId (PostgreSQL cluster system identifier as a JSON integer). Obtain operationSha256 from the reviewed wal_operation.sh source, then compare with the executable in the candidate image. An older image with a different writer cannot provide trusted observations. Derive the config digest from the separately retained, reviewed stage pgBackRest configuration for the intended R2 endpoint, bucket and repository prefix. Reconstructing that config from protected operator inputs is sufficient. Obtain the system identifier from a previously verified backup/restore record and confirm it against pg_control_system() on the live cluster. Never bootstrap both expectations from an unverified currently running server.

Independently provision EXPECTED_PROFILE_ID on the Worker as the lowercase SHA-256 of the ASCII string formed by joining crm-demo-wal-v2, the config digest, the operation executable digest and the decimal system identifier with vertical bars, without a trailing newline. The producer checks both installed digests, the current archive_command, enabled archive mode, empty archive_library and the live PostgreSQL ID. It calls the same verified executable for info that PostgreSQL uses for archive-push and the scheduler uses for check/backup. That executable ignores inherited environment settings, fixes the config path and disables supplementary config files for all operations. The producer counts only successful full sets from the latest database generation in the pinned repository. Both independent pins must be revalidated after changing the config or replacing the cluster. The monitoring bucket stores only the derived identifier and coarse job state, never credentials.

## Configuration

Use [settings.example.env](../../infra/stage/monitor/settings.example.env) as an operator inventory. The reviewable Worker template is [wrangler.example.toml](../../infra/stage/monitor/wrangler.example.toml). Personal email, Telegram and the dashboard can each be enabled or disabled independently. All three start disabled. The deployment token belongs on the operator side. Only the delivery credentials and dashboard password belong in Worker secrets. Configure the real sender address with a verified Resend sending domain, personal recipient address, a sending-only key, a Telegram bot token and the intended personal chat ID. An operator must initiate the personal conversation with the bot. Confirm the destination privately before enabling delivery. Use at least 32 random ASCII characters for the dashboard password.

Select an account, dedicated private monitoring bucket and HTTPS hostname. Add the custom-domain route and bucket binding to a private copy of the template. Keep preview endpoints off. Keep request header/body and outbound provider URL logging disabled; Telegram embeds its bot credential in the provider request path. Use the operator's approved deployment identity with only permissions needed for this Worker, route, cron and monitoring bucket. Supply Worker secrets through protected stdin or the provider's secure UI. Do not give the VPS the provider tokens or deployment credential. Do not give the Worker the database backup key.

After deployment authorization, generate an Ed25519 private key using OpenSSL in a root-only directory on the VPS at /etc/crm-wal-monitor/signing-key.pem with mode 0600. Put only the Base64-encoded 32-byte raw public key in PUBLIC_KEY. For OpenSSL-generated Ed25519 keys, the final 32 bytes of the DER SubjectPublicKeyInfo are the raw key. Keep the signing key separate from the backup-encryption key. Install heartbeat.py as /usr/local/libexec/crm-wal-heartbeat.py and configure HEARTBEAT_ENDPOINT in /etc/crm-wal-monitor/endpoint.env as the HTTPS monitor URL ending in /heartbeat. Install and verify the provided heartbeat service/timer before enabling them.

The signature covers the source identity, v2 schema version, repository profile, timer/job states and last successful timestamps, observation timestamp, backup/WAL timestamps, queue size, available bytes and backup-repository result. The Worker checks a strict schema, accepts observations up to 90 seconds old and 30 seconds ahead, and conditionally writes only a newer timestamp. Stored signatures are reverified on read. Clock synchronization is required. During planned key rotation, deploy the new public key and reset only the old dedicated monitoring object under operator control before starting the new signer. Keep backup objects untouched.

## Delivery and acceptance

The root dashboard requires HTTPS Basic authentication with username operator and its own random password. It returns only check time and coarse status. Each failing cron publishes a reason-only alert with a new correlation ID to each enabled recipient. Alerts repeat every five minutes while the fault persists. A failed channel leaves the other channel eligible for delivery. Healthy checks do not send outbound messages. A provider API acknowledgement proves provider acceptance; record actual receipt for each enabled channel.

Verify a healthy heartbeat, logged-out and authenticated dashboard access, then stop only the heartbeat producer in a supervised drill and confirm both chosen recipients receive the missing/stale heartbeat alert. Resume the producer and verify the dashboard clears. Exercise disabled-channel behavior and repository, capacity and queue failures in isolation. The monitor cannot report its own complete scheduler or Cloudflare account outage; detecting that requires an observer in a separate failure domain. A compromised VPS signing key can forge source measurements. These operational observations cannot authorize opening the recovery gate or establish independent security/replay history.

Provider references include [Cloudflare Cron Triggers](https://developers.cloudflare.com/workers/configuration/cron-triggers/), [R2 conditional writes](https://developers.cloudflare.com/r2/api/workers/workers-api-reference/), [Resend email](https://resend.com/docs/api-reference/emails/send-email) and [Telegram Bot API](https://core.telegram.org/bots/api#sendmessage).


## External deployment gates

Local Miniflare/workerd tests use its emulated R2 implementation. Before enabling the external monitor, exercise the exact deployed Worker and a dedicated private **test** bucket with a separate test signing key. Send three concurrent identical freshly signed v2 observations into an empty monitoring key. Require one HTTP 201 and two HTTP 409 responses. Then accept a newer signed observation with synthetic low disk space, reject replay of the first, and confirm the authenticated dashboard continues to show DISK_LOW. Also exercise the update precondition directly through a test-only Worker bound to that dedicated bucket. Seed a unique probe key, read its old ETag once and stage two distinct signed observation bodies A and B. Pass the **same captured ETag** to both operations before either result is known. Do not infer a shared ETag from simultaneous HTTP requests to the production handler: those requests can read different versions.

```js
const old = await bucket.head(probeKey);
const bodies = [signedA, signedB];
const results = await Promise.all(bodies.map(body =>
  bucket.put(probeKey, body, {onlyIf: {etagMatches: old.etag}})));
const winners = results.map((result, i) => result ? i : -1).filter(i => i >= 0);
if (winners.length !== 1) throw Error("CAS_UPDATE_WINNER_COUNT");
const winner = winners[0];
const readback = await bucket.get(probeKey);
if (readback?.etag !== results[winner].etag || await readback.text() !== bodies[winner])
  throw Error("CAS_UPDATE_READBACK_FAILED");
```

Record exactly one committed update and one null precondition failure, then the immediate uncached read matching the winner's exact bytes and ETag. Keep the probe isolated from the production Worker and backup bucket. Corrupt the synthetic signature in the dedicated test bucket and require HEARTBEAT_INVALID. Simulate an unavailable binding in the test deployment and require R2_UNAVAILABLE. Retain actual response counts, time and destination evidence. Never use the backup bucket for this test. Enable real channels only after restoring the reviewed bindings, production verification key and independent expected profile ID.

Before exposing the intake, configure edge rate limits scoped to POST /heartbeat on the chosen hostname. A starting per-IP ceiling of 10 requests per minute allows the five-minute producer and controlled retries. Also apply a zone-wide abuse ceiling suitable for the account, cap dashboard authentication attempts and verify a burst returns HTTP 429 at the edge while a valid publisher still succeeds afterward. The Worker additionally limits signed request bodies to 4096 bytes. Rate limits, live R2 concurrency and successful delivery to the intended recipients require direct deployment evidence.
