# Wave 3 Plan 2, Task 2

User authorized Plan 2 on wave-3 with small task commits and isolated real OpenBao tests. Task 2 implements the internal workload identity and secret store in commit 7a91fd5. [Approved design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md) and [implementation plan](../superpowers/plans/2026-12-01-wave-3-plan-2-connections-openbao.md).

Changed files are ISecretStore.cs, OpenBaoIdentity.cs and OpenBaoSecretStore.cs under src/Platform.Infrastructure/Secrets, plus tests/Integration/OpenBaoIdentityTests.cs. The client validates the wrapping token creation path and TTL, unwraps once, logs in using AppRole and renews on use. The client enforces a maximum lease of 15 minutes and a one-hour session deadline. Operator provisioning sets the single-use SecretID and server-side TTLs. The identity keeps the active token in process memory. Issuance after expiry, consumption or restart requires a fresh envelope from the operator.

The caller supplies a verified tenant, installation and direction when constructing the scoped store. Each reference is a generated UUID. KV v2 writes use create-only CAS and deletion uses the metadata path. Domain grant checks, database bindings and lifecycle ownership checks belong to subsequent tasks. Closed results include an operation correlation ID and a fixed reason. Failed calls log only those two fields.

The focused command was `.local/ci-dotnet/dotnet test tests/Integration --no-restore --filter FullyQualifiedName~OpenBaoIdentityTests`. RED produced CS0234 and CS0246 for the absent client types. The first GREEN run passed 4/4 against the pinned TLS fixture. Tests exercised successful write/read/revoke, denied cross-workload operations, used/expired/wrong-path wrapping tokens, expired workload token, manual reissue, wrong CA, sealed server, and captured application logs. The build reported three existing CA1416 warnings in ImageEvidenceSecretTests. Staged whitespace verification passed.

No deployment or public contract change. Deferred security findings from Task 1 remain open. Full suite, PostgreSQL, DemoModule E2E, outage and restore acceptance were not run for this client slice. Next review the interface and proceed to Task 3 binding and authorization tests.

Final focused run passed 5/5 in 56 seconds, including ActiveIdentityRenewsBeforeExpiry across the original lease deadline. No task blockers or outstanding implementation changes.
