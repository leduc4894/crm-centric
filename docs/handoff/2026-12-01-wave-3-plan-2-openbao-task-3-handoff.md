# Wave 3 Plan 2, Task 3

Task 3 implements tenant-bound installation and credential binding storage on branch `wave-3`, commit `64fb042`. The user authorized task commits and restricted the pinned OpenBao image to isolated tests pending an official patch. This slice used PostgreSQL alone. See the [approved design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md) and [Plan 2](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md).

The additive IntegrationBindings migration creates `integration.installations` and `integration.credential_bindings` with forced RLS, a tenant/installation foreign key, unique directional keys and a unique inbound lookup index. The internal SecretBindingStore verifies active tenant membership in a transaction. Database functions additionally require verified staff and owner/admin membership for management. A binding starts pending. PostgreSQL generates its opaque reference and records its audit atomically. The application role receives function execution only for these tables. Pre-auth lookup accepts an installation and inbound key and projects the tenant, reference and binding status. Domain consumers must verify the status and signature before using tenant authority. Task 4 owns activation after the external write.

Implementation files are DatabaseRoleGrants.cs, 20261201010000_IntegrationBindings.cs and SecretBindingStore.cs. SecretBindingTests.cs exercises the database and the store. MigrationTests.cs updates the expected schema inventory and migration history. No public contract changed.

## Verification

- RED used `.local/ci-dotnet/dotnet test tests/Integration --no-restore --filter FullyQualifiedName~SecretBindingTests`. Four assertions observed the absent installation table and the historical tenant check passed.
- The original function-level SET configuration failed under the restricted migration login. The lookup now saves and restores its two exact-key settings inside the function using transaction-local PostgreSQL configuration.
- Release solution build passed with three existing CA1416 warnings in ImageEvidenceSecretTests. Regenerated the Release migrator before running its subprocess tests. The schema inventory assertions initially failed on the added integration schema and were updated.
- `dotnet test tests/Integration -c Release --no-build --filter FullyQualifiedName~SecretBindingTests` passed 7/7, zero skipped, on real PostgreSQL. Coverage includes positive owner access, cross-tenant spoofing, unknown membership, restricted lookup, uniqueness, atomic audit failure, downgrade preservation and populated downgrade refusal.
- Combined regression command `dotnet test tests/Integration -c Release --no-restore --filter 'FullyQualifiedName~SecretBindingTests|FullyQualifiedName~RolePrivilegeTests|FullyQualifiedName~MigrationTests'` passed 13/13, zero skipped, in 1 minute 19 seconds.
- Staged whitespace check passed. No outstanding task implementation changes.

Full suite, DemoModule E2E, concurrent event duplicate, outage/recovery and restore drills were not run in this slice. Production approval remains pending the OpenBao patch. Next review Task 3 before proceeding to Task 4's operation ownership, fencing, reconciliation and safe activation. The installation table currently provides identity and tenant ownership. Catalog/manifest and installation management belong to later slices.
