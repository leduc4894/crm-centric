# Wave 2.5 default organization membership

Implemented Task 2 of the [plan](../superpowers/plans/2026-12-01-wave-2-5-default-organization.md) and [design](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md) on wave-2.5 in 3721dd6. The user authorized implementation with security review deferred. The runtime lookup uses the configured tenant, a validated access token and the existing tenant, membership and verified-staff locks. The authorized read seeks the configured UUID using the existing principal-list function on the same connection and transaction. The schema represents disabled memberships as inactive and suspended tenants as suspended. No migration or privilege expansion was needed.

Changed DefaultOrganizationEndpoints.cs, TenantAuthorization.cs, Program.cs, DefaultOrganizationTests.cs and DefinitionEndpointFixture.cs. The pre-existing untracked branch handoff is preserved.

## Verification

Used .NET SDK 10.0.403 and real PostgreSQL Testcontainers.

- `dotnet test tests/Integration/Integration.csproj --no-restore --filter FullyQualifiedName~DefaultOrganizationTests` initially failed all three new HTTP scenarios while nine parser cases passed. The route returned 404 and lookup completed without waiting for the revocation lock.
- The same command passed 12/12 on the final implementation. Assertions cover all four roles, a configured tenant after 25 earlier memberships, no-store and correlated Problems, authentication including wrong audience and token purpose, caller-supplied selectors, denied principals, tenant suspension/absence, configuration errors and a stopped database. A database-observed lock wait precedes revocation commit and both lookup and subsequent contact access deny the revoked member.
- `dotnet test tests/Integration/Integration.csproj --no-restore --filter 'FullyQualifiedName~DefaultOrganizationTests|FullyQualifiedName~TenantIsolationTests|FullyQualifiedName~TenantAuthorizationTests|FullyQualifiedName~OidcAuthenticationTests'` passed 48/48 before the final token-purpose and success-shape assertions, which passed in the final focused run. The fixture creates a uniquely named application role with NOSUPERUSER and NOBYPASSRLS. The lookup tests use that role with pool size one. Isolation regressions include context cleanup and revocation under contention.
- `git diff --check` passed. The full suite, hosted CI, rollout and P0 drills were not run.

Next steps are Task 2 review and the client slice. The contract security-review gate and P0 acceptance remain open. No push or deployment was performed.
