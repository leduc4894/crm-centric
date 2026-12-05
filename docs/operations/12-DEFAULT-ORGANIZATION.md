# Default organization rollout and rollback

## Inventory and selection

Rehearse first on an isolated synthetic database or an access-controlled copy. Confirm database and environment ownership before connecting. Take a protected backup and record the previous application revision and deployment configuration in the change record. Verify that the backup can be restored in isolation using the [recovery runbook](03-RECOVERY-AND-INCIDENT-RUNBOOK.md).

Run [the read-only inventory query](default-organization-inventory.sql) with an authorized inventory account that can see every tenant, membership, verified staff binding and contact under the deployment's RLS policies. A tenant-scoped application account can undercount. Retain the result only in the protected change record. It includes tenant UUIDs, status, total and active memberships, active owners with verified staff bindings, and all contacts including soft-deleted records.

Have the operator confirm the intended active organization and its owner against the deployment's authoritative records. If multiple organizations are in use, stop before rollout and obtain a separate decision about which users will retain access in this UI. Leave tenant records, contacts, memberships and links in place. Selection order, organization size and email address do not establish ownership.

For a new environment, a verified staff principal with the authorized platform permission `platform.tenants.create` uses `POST /api/v1/tenants`. Verify the resulting owner membership and audit record for the same issuer/sub. Follow the existing invitations and verified staff flow for other staff. If the deployment lacks a legitimately authorized creator or staff verification, stop provisioning and escalate to the identity operator. See [IdP configuration](05-IDP-CONFIGURATION.md).

## Configure and verify

Set `DefaultOrganization__TenantId` in the server deployment environment to the confirmed lowercase hyphenated nonzero UUID. The configuration key is `DefaultOrganization:TenantId`. Keep the inventory, credentials and setting out of client builds, tickets and application logs. The local Compose API accepts the same environment variable. Recreate every API replica to pick up an environment change. A plain container restart keeps the original environment. Check the authenticated lookup on each replica before reopening traffic.

Ready tabs revalidate on focus and every 60 seconds while the browser schedules timers. A changed selection disposes tenant-scoped drafts and cached results. Browser suspension and mixed API revisions can delay convergence. For an immediate cutover, quiesce writes across the change, drain old replicas and require fresh sessions before resuming access. Configuration changes do not revoke the underlying membership or disable the tenant-scoped API.

Sign in through the real IdP as the verified owner and as an authorized staff member. Confirm `GET /api/v1/organization/default` returns 200, the expected active organization and `Cache-Control: no-store`. Open the expected contact list and detail without selecting a tenant. Confirm role-specific operations against the API. Check a user with only another membership, and a revoked user, for 403 `TENANT_ACCESS_DENIED` and absence of prior contact data. Verify logout and account change. In a protected rehearsal, try an invalid setting and confirm 503 `DEFAULT_ORGANIZATION_CONFIGURATION_INVALID`. A database outage yields 503 `IDENTITY_STORE_UNAVAILABLE`. Authentication failures return 401. Record HTTP status, reason and correlation ID without headers, tokens or contact payloads.

## Roll back

Quiesce traffic if immediate consistency is required. Restore the previous known-good setting on all replicas and recreate them. For a rollback to the previous manual-picker release, restore the compatible web/API release pair and its original server configuration together. Reopen only after owner and denied-user smoke checks and reconciliation against the baseline inventory. A configuration-only rollback needs no data migration. Separately investigate any unexpected writes using the protected audit trail and recovery procedure. Record the environment, candidate revision, timing, inventory reconciliation and observed failures.
