# Direct event projection worker

The projection worker converts accepted encrypted inbox events into operator review items. It never creates or modifies contacts. It runs in the API process only when `DirectEvents:Projection:Enabled` is `true`. Accepted work remains durable if it is disabled, the database or OpenBao is unavailable, or the process stops. Enable it on at least one instance after provisioning; multiple instances share fenced database leases. Each pass processes at most one event per tenant, then waits the configured interval. Monitor `DIRECT_PROJECTION_WORKER_UNAVAILABLE`, `EVENT_REVIEW_UNAVAILABLE`, and `EVENT_REVIEW_LEASE_INVALID` reason tokens with correlation IDs; logs deliberately omit payloads, email, credentials and tenant identifiers.

Provision a dedicated LOGIN on the same PostgreSQL host and database as the API. Give it database CONNECT, `USAGE` on schema `platform`, and `EXECUTE` only on:

- `platform.list_direct_worker_tenants(uuid,integer)`
- `platform.claim_direct_projection(uuid,text,integer)`
- `platform.read_direct_projection(uuid,uuid,uuid)`
- `platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text)`

Do not grant raw table access, schema CREATE, role memberships, database CREATE, BYPASSRLS or superuser. The host validates the effective database privileges and FORCE RLS at startup and refuses processing if unsafe. Tenant discovery comes from the restricted persisted-tenant function, never event content. A disabled or retired connection does not delete its previously accepted projection work.

Configure `DirectEvents:Projection:DatabaseFile` as a protected file holding the worker connection configuration, `BaoOrigin` as the HTTPS OpenBao origin, `DecryptRole` and protected `DecryptRoleIdFile` and `DecryptWrapperFile` for a dedicated AppRole restricted to Transit decrypt of the inbox key. `AuthorityFile` may hold the trusted PEM authority for a private CA. `IntervalSeconds` is an integer between 1 and 3600. File protection and wrapper reissue follow the existing direct worker secret-file requirements; do not commit or log file contents. Keep this identity distinct from the API, ingress encryption, credential and attachment identities. OpenBao policy separation is operator-managed; startup does not independently audit all provider privileges. Keep SQL bind parameter logging disabled because a normalized email is passed transiently to the tenant-scoped publish function.

On a dependency outage the worker logs a sanitized reason and retries; an acquired lease expires after 60 seconds and can be reclaimed. Restarting does not discard work. Diagnose configuration and restore access before reissuing protected credentials; no replay or deletion is required. Switching the worker off is a reversible rollback of the scheduler, not a rollback of accepted events or the database migrations. After re-enabling, verify review backlog declines and that an accepted event without a workflow subscription reaches review. Full remote E2E, production policy verification and restore drills remain separate acceptance gates.
