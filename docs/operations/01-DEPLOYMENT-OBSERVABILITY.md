# Deployment, Observability, Backup, DR

## Environments
- Local: Docker Compose with CRM API, Web, Worker, PostgreSQL, IdP, DemoModule on separate network/container; optional Redis.
- Stage: production-like domain/TLS/idp, synthetic test tenants, contract/recovery drills.
- Prod: ingress TLS, isolated secrets manager, per-service runtime identity, separate DB backup, monitoring, deployment pipeline.

## Identity and hosts
- CRM deployment `crm.example.com`, IdP `auth.example.com`, module `trading.example.net` can be different origins, network providers and regions.
- TLS for all cross-host; secure cookies and CORS explicitly scoped; no blanket wildcard.
- Browser login via OIDC with PKCE, API validates access token. Avoid long-lived tokens in localStorage.

## Observability
- OpenTelemetry traces/metrics/log correlation → Grafana stack (Prometheus, Loki, Tempo) or managed equivalent.
- Key dashboards: p50/p95 API latency, 5xx, DB saturation, outbox lag, duplicate rate, DLQ depth, module health, per-tenant quota, workflow run duration, identity failures.
- Every closed error path emits reason token and correlation ID; redact contact personal data.
- Alerts: pending outbox age, DLQ > 0, failed reconciliation, backup fail, elevated authorization failure, webhook signature anomaly.

### Wave 0 local diagnostics (Plan 2, Task 1)

The API uses the built-in .NET JSON console formatter, one object per line.
Its envelope contains `Timestamp` (UTC with `Z`), `LogLevel`, `EventId`,
`Category`, `Message`, `State`, and `Scopes`. Application operation scopes
contain `service`, `eventName`, `correlationId`, and, when an Activity exists,
`traceId`/`spanId`. Closed HTTP errors add `reasonToken` in structured `State`.
Service names are `crm-api` and `crm-migrate`; current events are
`startup`, `configuration_failed`, `dependency_failed`, `migration_completed`,
and `migration_failed`. No trace exporter or collector is configured yet.

Every HTTP request receives a fresh server correlation ID. The error log's ID
matches the existing Problem body and `X-Correlation-Id`; a caller's header
cannot select it. W3C trace context is handled separately by ASP.NET Core.
Trace/span IDs come from the active Activity, with a locally owned W3C Activity
created and disposed only when no Activity exists.

Process results keep exactly one JSON root on the result stream: migration
success writes `status: migrated` to stdout; configuration/migration failure
writes `reasonToken` and `correlationId` to stderr and exits nonzero. Added
metadata uses the same owned field names, with `Timestamp` and `LogLevel` at
the root. Process output is a result document, so it does not add separate
console log entries to either result stream.

Request-start/finish logs from `Microsoft.AspNetCore.Hosting.Diagnostics` are
filtered because they include raw query strings. Safe host/routing events
remain enabled. EF Core and Npgsql diagnostic filters remain in place; app
errors record reason tokens instead of exceptions or connection metadata.
Application logging emits no health-success event per probe. Request bodies,
Authorization/Cookie headers, query values and raw exceptions are excluded.

Build the full solution before process tests, since the test fixture starts
the separately built migrator with `--no-build`:

```bash
dotnet build CrmPlatform.sln -c Release --no-restore
dotnet test tests/Integration/Integration.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~StructuredLoggingTests
```

## Reliability
- Health endpoints: liveness separate from readiness; CRM ready must not depend on external module being online.
- Outbox lease and replay, exponential retry, DLQ, operator replay with audit.
- Backup: daily full + WAL-based PITR where supported; restore monthly on isolated environment.
- Secrets rotation: webhook keys / client credentials, support overlap windows, audit revocation.
- Deploy: expand-contract DB migrations, staged rollouts, confirm read/write compatibility, rollback image and forward-fix schema where needed.

## Initial SLO proposals
- CRM API 99.9% monthly availability (after first production stabilization).
- 99% accepted events processed within 60s when dependencies healthy; benchmark and refine.
- RPO ≤15min/RTO ≤4h targets, validate restore drills; not guaranteed by architecture alone.
- Durability invariant áp dụng process/worker crash và network outage khi committed storage còn nguyên. Total storage loss nằm trong DR envelope có RPO riêng; không dùng availability percentage làm allowance mất accepted events. DR runbook: `03-RECOVERY-AND-INCIDENT-RUNBOOK.md`.

## Capacity
- Start single-tenant/small load benchmark; resource budgets per host. Avoid bundling Temporal/RabbitMQ/ClickHouse into MVP on a 16GB dev machine unless needed.

### Invitation transport and delivery

Serve the API over HTTPS or configure `Invites__TrustedTlsProxy` with the IP address of the single directly connected TLS terminator. The proxy must overwrite `X-Forwarded-Proto` with the client connection scheme and restrict access to its forwarding listener. Leave automatic unrestricted forwarded-header processing disabled. Plain HTTP is available to the Testing host and loopback Development clients. Keep invite bodies, response bodies and query strings out of proxy and application logs.

An authorized administrator receives the invite token once after the database acknowledges commit. If the connection fails during commit or delivery, review the tenant's invitation list and audit, revoke any matching pending invitation, then create and deliver a new invitation. A list or retry cannot recover the original token.

### Installation worker connection configuration

The installation worker supports `InstallationWorker__ConnectionFile` as an absolute path to a private file containing its database connection string. The file must be mode `0600`, nonempty, at most 4096 bytes and contain no newline or NUL; symlinks in the path and simultaneously specifying `ConnectionStrings__InstallationWorker` are rejected. A direct `ConnectionStrings__InstallationWorker` setting remains supported when no file is specified. Mount the file read-only from a trusted source whose file and parent directories cannot be replaced by untrusted processes: startup checks do not serialize file replacement. Do not put connection strings in images, logs or version control.

This configuration is not a production deployment: worker role provisioning, credential and process isolation, trusted publisher and egress policy bootstrap, and end-to-end validation remain required before enabling the worker.

An operator using the migration-owner connection can apply a reviewed installation trust and egress policy together with `Platform.Migrator --installation-policy /absolute/path/policy.json`. The JSON file contains exactly `trust` (the publisher trust snapshot), `allowedOrigins` (canonical HTTPS origins), `privateNetworks` (explicit private CIDRs), `expectedTrustRevision` and `expectedEgressRevision`. Revision mismatches reject the update; both changes commit together. Trust keys in this file are public verification keys, not credentials. Keep the policy file and its mount under trusted operator control.

A connection loss during commit returns `INSTALL_COMMIT_UNKNOWN`; inspect the actual trust and policy revisions before retrying. Policy publication alone does not configure or enable the worker and does not establish the trustworthiness of the migration executable, database owner or host.

`Platform.Migrator --installation-worker-role <role>` grants the installation runtime functions to an already-created dedicated login using the migration-owner connection and `Database__ApplicationRole`. It refuses the application role and rechecks the worker profile before and after grants. It does not create the login or distribute its credential. Run only from a trusted migration executable after verifying the schema and function definitions, and serialize administrative role/ACL changes externally throughout provisioning and operation; the SQL checks are snapshots and cannot prevent a privileged administrator changing privileges afterwards. An uncertain commit returns `INSTALL_COMMIT_UNKNOWN`; inspect the actual role before retrying.
