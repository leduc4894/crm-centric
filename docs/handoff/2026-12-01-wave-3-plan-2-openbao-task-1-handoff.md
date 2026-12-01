## Task 1 — real TLS OpenBao fixture

Implemented on wave-3 at ceaba3d. Changes cover infra/compose/images.lock.env, infra/openbao/openbao.hcl, tests/Integration/Fixtures/OpenBaoFixture.cs and tests/Integration/OpenBaoServerTests.cs.

The [latest official release](https://api.github.com/repos/openbao/openbao/releases/latest) returned v2.7.3. The [support policy](https://openbao.org/community/policies/support/) covers the latest release on a best-effort basis. The [publisher installation instructions](https://openbao.org/docs/install/) identify quay.io/openbao/openbao. The command `docker buildx imagetools inspect quay.io/openbao/openbao:2.7.3` returned OCI index sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9 with linux/amd64 and linux/arm64 among its platforms. Pull by tag and index digest succeeded.

RED and GREEN used `.local/ci-dotnet/dotnet test tests/Integration --no-restore --filter FullyQualifiedName~OpenBaoServerTests`. RED reported CS0246 for the absent OpenBaoFixture. GREEN passed 1/1 using real Docker. Three pre-existing CA1416 warnings reference ImageEvidenceSecretTests. Test covers untrusted TLS failure, init, sealed read failure, threshold unseal, KV v2 mount/write/read, snapshot retrieval and reseal. The ephemeral fixture uses a private host tmpfs directory for TLS, a container tmpfs for Raft, and runtime-generated shares and operator token. Post-run checks found no fixture container or TLS directory. No package dependency changes.

The HCL currently targets one node and the fixture's TLS and Raft paths. Subsequent tasks own persistent deployment, AppRole, restart and restore verification. No dependency or Semgrep gate rerun. Deferred failures and broader acceptance remain open.

User authorized Plan 2 SDD on wave-3. The fixture task follows [the design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md). Implementation committed. No blockers in this task. Next review the fixture against Task 1 and continue the plan in order.
