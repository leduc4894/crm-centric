# Default organization configuration

Set `DefaultOrganization__TenantId` in the API deployment after the operator selects the organization. The configuration key is `DefaultOrganization:TenantId`. Use the lowercase hyphenated UUID from the tenant inventory. The parser rejects missing, empty, zero, malformed, uppercase, braced, or whitespace-padded values. Keep the setting out of browser builds and logs.

The API contract reserves HTTP 503 with reason `DEFAULT_ORGANIZATION_CONFIGURATION_INVALID` for invalid configuration and `IDENTITY_STORE_UNAVAILABLE` for a store outage. Record the correlation ID when investigating either response. The parser runs when called. It adds no startup validation. Runtime lookup and rollout verification are pending.
