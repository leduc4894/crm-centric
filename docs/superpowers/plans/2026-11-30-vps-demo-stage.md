# VPS demo stage implementation plan

**Goal:** Make the existing CRM web and API available on the user's demo VPS over HTTPS with a dedicated Keycloak realm, keeping module authorization gate fail-closed.

**Architecture:** Preserve the current loopback-only local stack and database secrets. Add a separate, explicit stage overlay with production-mode Keycloak, exact HTTPS issuer and redirect origins, and a host TLS proxy. Serve prebuilt web assets and proxy only intended API routes. The stage is demo-only and does not establish independent recovery or issuer/receiver production evidence.

**Constraints:** No GitHub CI, no full test suite; no credentials in repository or logs. Do not expose PostgreSQL or Keycloak management; retain tenant checks, token validation, and the closed authorization gate. Preserve existing host state and unrelated workspace changes.

1. Define stage realm and a non-root Keycloak entrypoint; verify strict HTTPS origin, secrets handling, and the realm's PKCE/redirect settings with focused checks.
2. Add stage Compose overlay for exact OIDC issuer and internal upstreams. Validate rendered configuration and service health; do not open publicly on test-only configuration.
3. Configure TLS proxy with exact hostnames, private upstreams, safe headers and no access logs, then verify HTTPS, metadata issuer, health and login redirect behavior externally.
4. Establish a demo user and tenant using isolated generated credentials and an authenticated secure delivery path; keep gate closed. Record configuration, actual checks and limitations in the handoff.
