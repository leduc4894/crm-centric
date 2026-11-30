# Independent demo backup monitor

The prepared monitor runs on a Cloudflare Workers cron outside the CRM VPS. A five-minute producer on the VPS reads PostgreSQL archive statistics, the WAL queue, free space on the PostgreSQL data filesystem and the last successful full backup reported by pgBackRest against the configured backup repository. It sends a signed observation over HTTPS. The Worker stores the newest valid observation in a dedicated private monitoring bucket. It can evaluate that observation and contact enabled recipients while the VPS or operator workstation is offline. The Worker has no backup-bucket binding, database credentials or encryption key.

## Thresholds pinned in the Worker

| Check | Attention required |
|---|---|
| Heartbeat | Missing, invalid, older than 15 minutes, or over 30 seconds ahead of the monitor clock |
| Full backup | Missing or older than 30 hours |
| Archived WAL | Missing, older than 15 minutes, or the last archive attempt failed after the last success |
| Backlog | At least 32 pending WAL archive files |
| Disk | Less than 10 GiB available on the data filesystem |
| Repository | Stage cannot read healthy pgBackRest stanza information, or the Worker cannot read its monitoring bucket |

The producer and monitor run every five minutes. A stopped producer can take up to about 20 minutes to trigger notification, subject to actual cron execution. Archive age is meaningful because the separate stage archive check actively switches WAL. Repository metadata alone cannot establish that every historic segment remains restorable. Continue periodic isolated PITR drills.

## Configuration

Use [settings.example.env](../../infra/stage/monitor/settings.example.env) as an operator inventory. The reviewable Worker template is [wrangler.example.toml](../../infra/stage/monitor/wrangler.example.toml). Personal email, Telegram and the dashboard can each be enabled or disabled independently. All three start disabled. The deployment token belongs on the operator side. Only the delivery credentials and dashboard password belong in Worker secrets. Configure the real sender address with a verified Resend sending domain, personal recipient address, a sending-only key, a Telegram bot token and the intended personal chat ID. An operator must initiate the personal conversation with the bot. Confirm the destination privately before enabling delivery. Use at least 32 random ASCII characters for the dashboard password.

Select an account, dedicated private monitoring bucket and HTTPS hostname. Add the custom-domain route and bucket binding to a private copy of the template. Keep preview endpoints off. Keep request header/body and outbound provider URL logging disabled; Telegram embeds its bot credential in the provider request path. Use the operator's approved deployment identity with only permissions needed for this Worker, route, cron and monitoring bucket. Supply Worker secrets through protected stdin or the provider's secure UI. Do not give the VPS the provider tokens or deployment credential. Do not give the Worker the database backup key.

After deployment authorization, generate an Ed25519 private key using OpenSSL in a root-only directory on the VPS at /etc/crm-wal-monitor/signing-key.pem with mode 0600. Put only the Base64-encoded 32-byte raw public key in PUBLIC_KEY. For OpenSSL-generated Ed25519 keys, the final 32 bytes of the DER SubjectPublicKeyInfo are the raw key. Keep the signing key separate from the backup-encryption key. Install heartbeat.py as /usr/local/libexec/crm-wal-heartbeat.py and configure HEARTBEAT_ENDPOINT in /etc/crm-wal-monitor/endpoint.env as the HTTPS monitor URL ending in /heartbeat. Install and verify the provided heartbeat service/timer before enabling them.

The signature covers the source identity, schema version, observation timestamp, backup/WAL timestamps, queue size, available bytes and backup-repository result. The Worker checks a strict schema, accepts observations up to 90 seconds old and 30 seconds ahead, and conditionally writes only a newer timestamp. Stored signatures are reverified on read. Clock synchronization is required. During planned key rotation, deploy the new public key and reset only the old dedicated monitoring object under operator control before starting the new signer. Keep backup objects untouched.

## Delivery and acceptance

The root dashboard requires HTTPS Basic authentication with username operator and its own random password. It returns only check time and coarse status. Each failing cron publishes a reason-only alert with a new correlation ID to each enabled recipient. Alerts repeat every five minutes while the fault persists. A failed channel leaves the other channel eligible for delivery. Healthy checks do not send outbound messages. A provider API acknowledgement proves provider acceptance; record actual receipt for each enabled channel.

Verify a healthy heartbeat, logged-out and authenticated dashboard access, then stop only the heartbeat producer in a supervised drill and confirm both chosen recipients receive the missing/stale heartbeat alert. Resume the producer and verify the dashboard clears. Exercise disabled-channel behavior and repository, capacity and queue failures in isolation. The monitor cannot report its own complete scheduler or Cloudflare account outage; detecting that requires an observer in a separate failure domain. A compromised VPS signing key can forge source measurements. These operational observations cannot authorize opening the recovery gate or establish independent security/replay history.

Provider references include [Cloudflare Cron Triggers](https://developers.cloudflare.com/workers/configuration/cron-triggers/), [R2 conditional writes](https://developers.cloudflare.com/r2/api/workers/workers-api-reference/), [Resend email](https://resend.com/docs/api-reference/emails/send-email) and [Telegram Bot API](https://core.telegram.org/bots/api#sendmessage).
